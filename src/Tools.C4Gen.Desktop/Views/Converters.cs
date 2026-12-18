using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>true → Collapsed (обратное к BooleanToVisibilityConverter).</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not Visibility.Visible;
}

/// <summary>null или пустая строка → Collapsed.</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null || value is string { Length: 0 } ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Вид связи → цвет метки (как в spec.c4).</summary>
public sealed class RelationKindBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var color = (value as string) switch
        {
            "proxy" => "#9E9E9E",
            "http" => "#7C4DFF",
            "grpc" => "#5C6BC0",
            "async" => "#FFB300",
            "uses" => "#78909C",
            "hosts" => "#607D8B",
            _ => "#546E7A",
        };
        return new System.Windows.Media.BrushConverter().ConvertFromString(color)!;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}


/// <summary>Ширина карточки с учётом места для таблицы на окнах 1280 и 1440.</summary>
public sealed class CardWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double width ? Math.Clamp((width - 12) / 2.12, 340, 570) : 428d;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
