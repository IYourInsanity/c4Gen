using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using Tools.C4Gen.Desktop.Editor;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>
/// Колонки DataGrid из данных (<see cref="ObjectTableNode.Columns"/>): одна разметка таблицы на реестр «Элементы» и акторов.
/// Текст — стили CellText / CellMono (до двух строк, полный — в подсказке), флажок — «вкл» записи, точка-статус (стиль
/// StatusDot), id с точкой «не сохранено». Текстовые колонки делят оставшееся место: таблица не прокручивается вбок.
/// Выбранная строка прокручивается в видимую часть (переход из «Проблем» и «Что изменится»).
/// </summary>
public static class TableColumns
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(IReadOnlyList<TableColumn>), typeof(TableColumns), new PropertyMetadata(null, OnSourceChanged));

    public static IReadOnlyList<TableColumn>? GetSource(DependencyObject d) => (IReadOnlyList<TableColumn>?)d.GetValue(SourceProperty);
    public static void SetSource(DependencyObject d, IReadOnlyList<TableColumn>? value) => d.SetValue(SourceProperty, value);

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid) return;
        grid.Columns.Clear();
        grid.SelectionChanged -= ScrollToSelected;
        grid.Loaded -= ScrollToSelected;
        if (e.NewValue is not IReadOnlyList<TableColumn> columns) return;
        foreach (var column in columns) grid.Columns.Add(Build(column));
        grid.SelectionChanged += ScrollToSelected;
        grid.Loaded += ScrollToSelected;
    }

    private static void ScrollToSelected(object sender, RoutedEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: { } item } grid)
            grid.Dispatcher.InvokeAsync(() => grid.ScrollIntoView(item), System.Windows.Threading.DispatcherPriority.Background);
    }

    private static readonly BooleanToVisibilityConverter DotVisibility = new();

    /// <summary>«!» у id записи: виден, пока у записи есть места проверки ссылок этого уровня (0.7.7).</summary>
    private static FrameworkElementFactory Mark(string property, string brush, string tip)
    {
        var mark = new FrameworkElementFactory(typeof(TextBlock));
        mark.SetValue(DockPanel.DockProperty, Dock.Right);
        mark.SetValue(TextBlock.TextProperty, "!");
        mark.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        mark.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
        mark.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        mark.SetValue(FrameworkElement.ToolTipProperty, tip);
        mark.SetResourceReference(TextBlock.ForegroundProperty, brush);
        mark.SetBinding(UIElement.VisibilityProperty, new Binding(property) { Mode = BindingMode.OneWay, Converter = DotVisibility });
        return mark;
    }

    /// <summary>Пометка «Авто» у id: элемент найден по соглашениям, в c4gen.json его нет (UI-01).</summary>
    private static FrameworkElementFactory AutoMark()
    {
        var mark = new FrameworkElementFactory(typeof(Border));
        mark.SetValue(DockPanel.DockProperty, Dock.Right);
        mark.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        mark.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        mark.SetValue(Border.PaddingProperty, new Thickness(5, 0, 5, 1));
        mark.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 0, 2, 0));
        mark.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        mark.SetValue(FrameworkElement.ToolTipProperty, "Найден по соглашениям анализатора. Только просмотр: в c4gen.json не записывается");
        mark.SetResourceReference(Border.BorderBrushProperty, "C.Outline");
        mark.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(ListItemNode.IsAuto)) { Mode = BindingMode.OneWay, Converter = DotVisibility });
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetValue(TextBlock.TextProperty, "Авто");
        text.SetValue(TextBlock.FontSizeProperty, 11.0);
        text.SetResourceReference(TextBlock.ForegroundProperty, "C.TextSoft");
        mark.AppendChild(text);
        return mark;
    }

    private static DataGridColumn Build(TableColumn c)
    {
        FrameworkElementFactory cell;
        switch (c.Kind)
        {
            case ColumnKind.Status:
                cell = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
                cell.SetResourceReference(FrameworkElement.StyleProperty, "StatusDot");
                cell.SetBinding(FrameworkElement.TagProperty, new Binding(c.Path) { Mode = BindingMode.OneWay });
                cell.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(ListItemNode.StatusTip)) { Mode = BindingMode.OneWay });
                break;

            case ColumnKind.Check:
                cell = new FrameworkElementFactory(typeof(CheckBox));
                cell.SetBinding(ToggleButton.IsCheckedProperty, new Binding(c.Path)
                {
                    Mode = BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
                });
                cell.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                cell.SetValue(FrameworkElement.ToolTipProperty, "Включён. Выключенный элемент не попадает на схему вместе со связями");
                // у строки «Авто» флажка нет: её не включить и не выключить (UI-01)
                cell.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(ListItemNode.CanToggle)) { Mode = BindingMode.OneWay, Converter = DotVisibility });
                break;

            case ColumnKind.IdWithType:
            case ColumnKind.Id:
                // id и точка «запись изменена и не сохранена» (0.7.17) рядом, как в макете 16
                cell = new FrameworkElementFactory(typeof(DockPanel));
                cell.SetValue(DockPanel.LastChildFillProperty, true);
                var dot = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
                dot.SetValue(DockPanel.DockProperty, Dock.Right);
                dot.SetValue(FrameworkElement.WidthProperty, 7.0);
                dot.SetValue(FrameworkElement.HeightProperty, 7.0);
                dot.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 0, 4, 0));
                dot.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
                dot.SetValue(FrameworkElement.ToolTipProperty, "Запись изменена и не сохранена");
                dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "C.Accent");
                dot.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(ListItemNode.HasChanges)) { Mode = BindingMode.OneWay, Converter = DotVisibility });
                var id = new FrameworkElementFactory(typeof(TextBlock));
                id.SetBinding(TextBlock.TextProperty, new Binding(c.Path) { Mode = BindingMode.OneWay });
                id.SetResourceReference(FrameworkElement.StyleProperty, "CellMono");
                // ошибка и предупреждение ссылок в записи (0.7.7): «!» красный или жёлтый
                var error = Mark(nameof(ListItemNode.HasError), "C.SevError", "Ошибки ссылок в записи");
                var warning = Mark(nameof(ListItemNode.HasWarningOnly), "C.SevWarning", "Предупреждения в записи");
                cell.AppendChild(dot);
                cell.AppendChild(AutoMark());
                cell.AppendChild(error);
                cell.AppendChild(warning);
                if (c.Kind == ColumnKind.IdWithType)
                {
                    var lines = new FrameworkElementFactory(typeof(StackPanel));
                    var type = new FrameworkElementFactory(typeof(TextBlock));
                    type.SetBinding(TextBlock.TextProperty, new Binding(nameof(ListItemNode.TypeText)));
                    type.SetResourceReference(FrameworkElement.StyleProperty, "CellText");
                    type.SetResourceReference(TextBlock.ForegroundProperty, "C.TextSoft");
                    type.SetValue(TextBlock.FontSizeProperty, 12.0);
                    type.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
                    id.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
                    lines.AppendChild(id);
                    lines.AppendChild(type);
                    cell.AppendChild(lines);
                }
                else cell.AppendChild(id);
                break;

            case ColumnKind.MonoWithLinks:
                // «Найти по» и под ним «связей · N» (v74, макет 30); без связей вторая строка скрыта
                cell = new FrameworkElementFactory(typeof(StackPanel));
                cell.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
                var find = new FrameworkElementFactory(typeof(TextBlock));
                find.SetBinding(TextBlock.TextProperty, new Binding(c.Path) { Mode = BindingMode.OneWay });
                find.SetResourceReference(FrameworkElement.StyleProperty, "CellMono");
                var links = new FrameworkElementFactory(typeof(TextBlock));
                links.SetBinding(TextBlock.TextProperty, new Binding(nameof(ListItemNode.LinksText)) { Mode = BindingMode.OneWay });
                links.SetResourceReference(FrameworkElement.StyleProperty, "CellText");
                links.SetResourceReference(TextBlock.ForegroundProperty, "C.TextSoft");
                links.SetValue(TextBlock.FontSizeProperty, 12.0);
                links.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(ListItemNode.HasLinks)) { Mode = BindingMode.OneWay, Converter = DotVisibility });
                cell.AppendChild(find);
                cell.AppendChild(links);
                break;

            default:
                cell = new FrameworkElementFactory(typeof(TextBlock));
                cell.SetBinding(TextBlock.TextProperty, new Binding(c.Path) { Mode = BindingMode.OneWay });
                cell.SetResourceReference(FrameworkElement.StyleProperty, c.Kind == ColumnKind.Mono ? "CellMono" : "CellText");
                break;
        }
        return new DataGridTemplateColumn
        {
            Header = c.Header,
            Width = c.Kind is ColumnKind.Check or ColumnKind.Status
                ? new DataGridLength(c.Width)
                : new DataGridLength(c.Star ? 1.4 : 1, DataGridLengthUnitType.Star),
            MinWidth = 20,
            IsReadOnly = c.Kind != ColumnKind.Check,
            CanUserResize = c.Kind is not (ColumnKind.Check or ColumnKind.Status),
            CellTemplate = new DataTemplate { VisualTree = cell },
        };
    }
}
