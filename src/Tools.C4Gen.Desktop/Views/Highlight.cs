using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>Текст с подсвеченным совпадением: <c>v:Highlight.Text</c> и <c>v:Highlight.Query</c> на TextBlock.</summary>
public static class Highlight
{
    private static readonly Brush Back = Frozen(Color.FromRgb(0x6B, 0x5A, 0x16));

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(Highlight), new PropertyMetadata("", OnChanged));

    public static readonly DependencyProperty QueryProperty =
        DependencyProperty.RegisterAttached("Query", typeof(string), typeof(Highlight), new PropertyMetadata("", OnChanged));

    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);
    public static string GetQuery(DependencyObject element) => (string)element.GetValue(QueryProperty);
    public static void SetQuery(DependencyObject element, string value) => element.SetValue(QueryProperty, value);

    private static void OnChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBlock block) return;
        var text = GetText(block) ?? "";
        var query = GetQuery(block) ?? "";
        var at = query.Length == 0 ? -1 : text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        block.Inlines.Clear();
        if (at < 0)
        {
            block.Inlines.Add(new Run(text));
            return;
        }
        block.Inlines.Add(new Run(text[..at]));
        block.Inlines.Add(new Run(text.Substring(at, query.Length)) { Background = Back, Foreground = Brushes.White });
        block.Inlines.Add(new Run(text[(at + query.Length)..]));
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
