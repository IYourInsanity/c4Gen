using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Tools.C4Gen.Desktop.Editor;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>
/// Выбор элемента модели с фильтром при вводе (UI-02). Запрос живёт только в поле:
/// Value меняется выбором из списка или Enter на точном id. В режиме AddsToList выбор
/// только подставляет id в поле, добавляет его «+» или Enter (событие Submitted).
/// </summary>
public partial class ElementPicker : UserControl
{
    public static readonly DependencyProperty ChoicesProperty = DependencyProperty.Register(nameof(Choices),
        typeof(IReadOnlyList<ElementChoice>), typeof(ElementPicker),
        new PropertyMetadata(Array.Empty<ElementChoice>(), (d, _) => ((ElementPicker)d).ChoicesChanged()));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value),
        typeof(string), typeof(ElementPicker),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((ElementPicker)d).ShowValue()));

    public static readonly DependencyProperty AddsToListProperty = DependencyProperty.Register(nameof(AddsToList),
        typeof(bool), typeof(ElementPicker), new PropertyMetadata(false));

    private bool updating;
    private bool searching;

    public ElementPicker() => InitializeComponent();

    public IReadOnlyList<ElementChoice> Choices
    {
        get => (IReadOnlyList<ElementChoice>?)GetValue(ChoicesProperty) ?? [];
        set => SetValue(ChoicesProperty, value);
    }

    /// <summary>Выбранный id. В режиме AddsToList не используется.</summary>
    public string Value
    {
        get => (string?)GetValue(ValueProperty) ?? "";
        set => SetValue(ValueProperty, value);
    }

    /// <summary>Поле добавления в список («Кроме элементов»): выбор подставляет id, добавляет Submit.</summary>
    public bool AddsToList
    {
        get => (bool)GetValue(AddsToListProperty);
        set => SetValue(AddsToListProperty, value);
    }

    public static readonly RoutedEvent SubmittedEvent = EventManager.RegisterRoutedEvent(nameof(Submitted),
        RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ElementPicker));

    /// <summary>Id для добавления в список: Enter или «+» на точном id. Аргумент — ElementSubmittedEventArgs.</summary>
    public event RoutedEventHandler Submitted
    {
        add => AddHandler(SubmittedEvent, value);
        remove => RemoveHandler(SubmittedEvent, value);
    }

    public string Text => input.Text;
    public bool IsListOpen => popup.IsOpen;
    public IReadOnlyList<ElementChoice> Shown => list.ItemsSource as ElementChoice[] ?? [];
    public ElementChoice? Highlighted => list.SelectedItem as ElementChoice;
    public bool NothingFound => nothing.Visibility == Visibility.Visible;

    /// <summary>Кнопка «+»: добавить id из поля. Поисковый текст без точного совпадения не добавляется.</summary>
    public bool Submit()
    {
        Close();
        return Commit();
    }

    private string Query => searching ? input.Text : "";

    private void ChoicesChanged()
    {
        Close();
        if (!AddsToList) ShowValue();
    }

    private void ShowValue()
    {
        if (AddsToList) return;
        searching = false;
        SetText(Value);
    }

    private void SetText(string text)
    {
        updating = true;
        input.Text = text;
        input.CaretIndex = text.Length;
        updating = false;
    }

    private void InputChanged(object sender, TextChangedEventArgs e)
    {
        if (updating) return;
        searching = true;
        Show(input.Text);
    }

    private void Show(string query)
    {
        if (Choices.Count == 0)
        {
            Close();
            return;
        }
        var items = ElementSearch.Filter(Choices, query);
        list.ItemsSource = items;
        var found = items.Length > 0;
        nothing.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
        list.Visibility = found ? Visibility.Visible : Visibility.Collapsed;
        // При пустом запросе подсвечен текущий выбор: Enter после очистки поля его не меняет.
        list.SelectedIndex = query.Trim().Length > 0 ? (found ? 0 : -1)
            : AddsToList ? -1 : Array.FindIndex(items, c => c.Id == Value);
        popup.IsOpen = true;
        if (list.SelectedItem is { } item) list.ScrollIntoView(item);
    }

    private void Close() => popup.IsOpen = false;

    private void Move(int delta)
    {
        var count = list.Items.Count;
        if (count == 0) return;
        var index = list.SelectedIndex;
        list.SelectedIndex = index < 0 ? (delta > 0 ? 0 : count - 1) : Math.Clamp(index + delta, 0, count - 1);
        list.ScrollIntoView(list.SelectedItem);
    }

    private void InputKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up or Key.PageDown or Key.PageUp when Choices.Count > 0:
                var step = e.Key switch { Key.Down => 1, Key.Up => -1, Key.PageDown => 8, _ => -8 };
                if (popup.IsOpen) Move(step);
                else Show(Query);
                e.Handled = true;
                break;
            case Key.Enter:
                if (popup.IsOpen)
                {
                    if (list.SelectedItem is ElementChoice choice) Choose(choice);
                }
                else Commit();
                e.Handled = true;
                break;
            case Key.Escape:
                if (!popup.IsOpen && (AddsToList || !searching)) return;
                Close();
                if (!AddsToList) ShowValue();
                e.Handled = true;
                break;
            case Key.Tab:
                Close();
                break;
        }
    }

    private void Choose(ElementChoice choice)
    {
        Close();
        searching = false;
        if (!AddsToList && Value != choice.Id) Value = choice.Id;
        SetText(choice.Id);
    }

    private bool Commit()
    {
        var id = ElementSearch.Resolve(Choices, input.Text);
        if (id is null)
        {
            // Запрос без точного id не сохраняется: показываем, что нашлось по нему.
            if (input.Text.Trim().Length > 0) Show(input.Text);
            return false;
        }
        searching = false;
        if (AddsToList)
        {
            RaiseEvent(new ElementSubmittedEventArgs(SubmittedEvent, id));
            SetText("");
        }
        else
        {
            if (Value != id) Value = id;
            SetText(id);
        }
        return true;
    }

    private void InputLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is DependencyObject target && (IsInside(target, list) || IsInside(target, toggle))) return;
        Close();
        if (AddsToList) return;
        // Пока модели нет, списка нет: id вводится вручную и сохраняется, как раньше, при уходе из поля.
        if (Choices.Count == 0 && searching) Commit();
        else ShowValue();
    }

    private static bool IsInside(DependencyObject target, DependencyObject container)
    {
        for (var node = target; node is not null; node = Parent(node))
            if (ReferenceEquals(node, container)) return true;
        return false;
    }

    private static DependencyObject? Parent(DependencyObject node) =>
        node is Visual ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);

    private void ToggleList(object sender, RoutedEventArgs e)
    {
        input.Focus();
        if (popup.IsOpen) Close();
        else Show(Query);
    }

    private void PopupOpened(object? sender, EventArgs e) => toggle.IsHitTestVisible = false;

    private void PopupClosed(object? sender, EventArgs e) => toggle.IsHitTestVisible = true;

    private void ListClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        for (var node = source; node is not null && !ReferenceEquals(node, list); node = Parent(node))
            if (node is ListBoxItem { DataContext: ElementChoice choice })
            {
                Choose(choice);
                e.Handled = true;
                return;
            }
    }
}

public sealed class ElementSubmittedEventArgs(RoutedEvent routedEvent, string id) : RoutedEventArgs(routedEvent)
{
    public string Id => id;
}
