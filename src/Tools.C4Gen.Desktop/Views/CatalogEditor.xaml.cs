using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop.Views;

public partial class CatalogEditor : UserControl
{
    public CatalogEditor() => InitializeComponent();

    private void ChooseColor(object sender, RoutedEventArgs e)
    {
        if (DataContext is CatalogsViewModel { SelectedKind: { IsEditable: true } row })
            row.Color = ((Button)sender).DataContext as string;
    }

    private void ResetColor(object sender, RoutedEventArgs e)
    {
        if (DataContext is CatalogsViewModel { SelectedKind: { IsEditable: true } row }) row.Color = null;
    }

    private void ScrollToRow(object sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: { } item } grid) grid.ScrollIntoView(item);
    }
}

public sealed class CatalogBrush : IValueConverter
{
    internal static Brush Of(string? name) => name switch
    {
        "secondary" => Brushes.MediumPurple, "muted" => Brushes.Gray, "slate" => Brushes.SlateGray,
        "blue" => Brushes.DodgerBlue, "indigo" => Brushes.MediumSlateBlue, "sky" => Brushes.DeepSkyBlue,
        "red" => Brushes.IndianRed, "gray" => Brushes.DarkGray, "green" => Brushes.MediumSeaGreen,
        "amber" => Brushes.Orange, _ => Brushes.CornflowerBlue
    };
    public object Convert(object value, Type type, object parameter, CultureInfo culture) => Of(value as string);
    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Условный образец оформления, без запуска сервера LikeC4.</summary>
public sealed class CatalogPreview : FrameworkElement
{
    private KindRow? row;
    public CatalogPreview()
    {
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is CatalogsViewModel old) old.PropertyChanged -= SelectionChanged;
            if (e.NewValue is CatalogsViewModel next) next.PropertyChanged += SelectionChanged;
            Attach();
        };
    }

    private void SelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CatalogsViewModel.SelectedKind) or nameof(CatalogsViewModel.Tab)) Attach();
    }

    private void Attach()
    {
        if (row is not null) row.PropertyChanged -= Redraw;
        row = (DataContext as CatalogsViewModel)?.SelectedKind;
        if (row is not null) row.PropertyChanged += Redraw;
        InvalidateVisual();
    }

    private void Redraw(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        if (row is null || DataContext is not CatalogsViewModel vm) return;
        var brush = CatalogBrush.Of(row.EffectiveColor);
        var pen = new Pen(brush, 2);
        dc.PushTransform(new TranslateTransform(ActualWidth / 2, ActualHeight / 2));
        if (vm.IsRelation)
        {
            dc.DrawRoundedRectangle(Brushes.DimGray, null, new Rect(-118, -15, 42, 30), 4, 4);
            dc.DrawRoundedRectangle(Brushes.DimGray, null, new Rect(76, -15, 42, 30), 4, 4);
            var line = pen.Clone();
            line.DashStyle = row.EffectiveLine switch { "dotted" => DashStyles.Dot, "dashed" => DashStyles.Dash, _ => DashStyles.Solid };
            dc.DrawLine(line, new Point(-76, 0), new Point(row.EffectiveHead == "none" ? 76 : 62, 0));
            var arrow = row.EffectiveHead switch
            {
                "diamond" or "odiamond" => "M60,0 L68,-6 76,0 68,6 Z",
                "crow" => "M76,-7 L62,0 76,7 M62,0 L76,0",
                "open" or "vee" => "M63,-7 L76,0 63,7 M62,0 L76,0",
                "none" => null,
                _ => "M62,-6 L76,0 62,6 Z"
            };
            if (arrow is not null) dc.DrawGeometry(row.EffectiveHead is "normal" or "diamond" ? brush : null, pen, Geometry.Parse(arrow));
        }
        else
        {
            var shape = vm.IsTag ? "tag" : row.EffectiveShape;
            var path = shape switch
            {
                "tag" => "M-35,-14 L18,-14 35,0 18,14 -35,14 Z",
                "person" => "M-9,-11 A9,9 0 1 1 9,-11 A9,9 0 1 1 -9,-11 M-20,20 Q-20,1 0,1 Q20,1 20,20 Z",
                "storage" or "cylinder" => "M-28,-13 C-28,-23 28,-23 28,-13 L28,13 C28,23 -28,23 -28,13 Z M-28,-13 C-28,-3 28,-3 28,-13",
                "queue" => "M-29,-15 L29,-15 C41,-15 41,15 29,15 L-29,15 C-41,15 -41,-15 -29,-15 M29,-15 C17,-15 17,15 29,15",
                "browser" => "M-33,-19 H33 V19 H-33 Z M-33,-10 H33",
                "mobile" => "M-12,-21 H12 V21 H-12 Z M-4,16 H4",
                _ => "M-33,-17 H33 V17 H-33 Z"
            };
            dc.DrawGeometry(brush, new Pen(Brushes.WhiteSmoke, 1), Geometry.Parse(path));
        }
        dc.Pop();
    }
}
