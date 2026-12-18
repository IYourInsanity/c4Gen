using Tools.C4Gen.Desktop.Editor;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>
/// Выдвижная карточка таблицы (0.7.16): Esc внутри таблицы или карточки закрывает её командой <c>CloseOnEscape</c>.
/// Перед закрытием недописанное поле дописывается в запись: поля со сменой по потере фокуса (вид, тип, способ) иначе
/// потеряли бы значение — свёрнутая карточка фокус не отдаёт. Открытый выпадающий список Esc закрывает сам.
/// </summary>
public static class CardDrawer
{
    // Прокрутка принадлежит выбранной записи. Смена строки не должна прятать начало новой карточки.
    public static readonly DependencyProperty ScrollForProperty = DependencyProperty.RegisterAttached(
        "ScrollFor", typeof(ListItemNode), typeof(CardDrawer),
        new PropertyMetadata(null, (d, _) => ((ScrollViewer)d).ScrollToTop()));

    public static ListItemNode? GetScrollFor(DependencyObject d) => (ListItemNode?)d.GetValue(ScrollForProperty);
    public static void SetScrollFor(DependencyObject d, ListItemNode? value) => d.SetValue(ScrollForProperty, value);

    public static readonly DependencyProperty CloseOnEscapeProperty = DependencyProperty.RegisterAttached(
        "CloseOnEscape", typeof(ICommand), typeof(CardDrawer), new PropertyMetadata(null, OnChanged));

    public static ICommand? GetCloseOnEscape(DependencyObject d) => (ICommand?)d.GetValue(CloseOnEscapeProperty);
    public static void SetCloseOnEscape(DependencyObject d, ICommand? value) => d.SetValue(CloseOnEscapeProperty, value);

    public static readonly DependencyProperty ChooseTypeProperty = DependencyProperty.RegisterAttached(
        "ChooseType", typeof(bool), typeof(CardDrawer), new PropertyMetadata(false, OnChooseTypeChanged));

    public static bool GetChooseType(DependencyObject d) => (bool)d.GetValue(ChooseTypeProperty);
    public static void SetChooseType(DependencyObject d, bool value) => d.SetValue(ChooseTypeProperty, value);

    private static void OnChooseTypeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Button button) return;
        button.Click -= ShowTypes;
        if (e.NewValue is true) button.Click += ShowTypes;
    }

    private static void ShowTypes(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ObjectTableNode table } button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var type in table.TypeFilters.Skip(1))
            menu.Items.Add(new MenuItem
            {
                Header = $"{CardLayout.TypeName(type)}  ·  {type}",
                Command = table.AddCommand, CommandParameter = type,
            });
        menu.IsOpen = true;
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.KeyDown -= OnKeyDown;
        if (e.NewValue is not null) element.KeyDown += OnKeyDown;
    }

    private static void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled || sender is not DependencyObject d) return;
        if (GetCloseOnEscape(d) is not { } command || !command.CanExecute(null)) return;
        Commit(Keyboard.FocusedElement as DependencyObject);
        command.Execute(null);
        e.Handled = true;
    }

    /// <summary>Записать значение поля с фокусом: текстовое поле или редактируемый выпадающий список, в котором оно лежит.</summary>
    public static void Commit(DependencyObject? focused)
    {
        for (var node = focused; node is not null; node = (node is Visual ? VisualTreeHelper.GetParent(node) : null) ?? LogicalTreeHelper.GetParent(node))
        {
            if (node is ComboBox combo)
            {
                combo.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
                combo.GetBindingExpression(System.Windows.Controls.Primitives.Selector.SelectedValueProperty)?.UpdateSource();
                return;
            }
            if (node is TextBox box && node == focused)
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (node is DataGrid or Window) return;
        }
    }
}
