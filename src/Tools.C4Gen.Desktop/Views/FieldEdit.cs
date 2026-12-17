using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Tools.C4Gen.Desktop.Editor;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>
/// Начало и конец правки строкового поля (0.7.18): <c>v:FieldEdit.Track="True"</c> на TextBox поля <see cref="ScalarNode"/> сообщает узлу,
/// когда поле получило фокус и когда правка закончена — Enter или уход из поля. Так «Переименовать везде» спрашивает один раз,
/// когда id готов, а не на каждую букву: привязка текста обновляет конфиг по ходу набора.
/// </summary>
public static class FieldEdit
{
    public static readonly DependencyProperty TrackProperty =
        DependencyProperty.RegisterAttached("Track", typeof(bool), typeof(FieldEdit), new PropertyMetadata(false, OnTrackChanged));

    public static bool GetTrack(DependencyObject element) => (bool)element.GetValue(TrackProperty);

    public static void SetTrack(DependencyObject element, bool value) => element.SetValue(TrackProperty, value);

    private static void OnTrackChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBox box) return;
        box.GotKeyboardFocus -= OnGotFocus;
        box.LostKeyboardFocus -= OnLostFocus;
        box.PreviewKeyDown -= OnKeyDown;
        if (e.NewValue is not true) return;
        box.GotKeyboardFocus += OnGotFocus;
        box.LostKeyboardFocus += OnLostFocus;
        box.PreviewKeyDown += OnKeyDown;
    }

    private static void OnGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: ScalarNode node }) node.EditStarted();
    }

    private static void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e) => Finish(sender);

    private static void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Finish(sender);
    }

    private static void Finish(object sender)
    {
        if (sender is TextBox { DataContext: ScalarNode node } box) node.EditFinished(box.Text);
    }
}
