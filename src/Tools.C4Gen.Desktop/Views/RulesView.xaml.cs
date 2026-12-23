using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop.Views;

public partial class RulesView : UserControl
{
    private RulesViewModel? rules;
    private bool syncing;

    public RulesView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (rules is null && DataContext is MainViewModel main) Setup(main.Rules);
        };
    }

    public void FocusSearch()
    {
        search.Focus();
        search.SelectAll();
    }

    /// <summary>
    /// TextEditor (AvalonEdit) не умеет привязку Text — синхронизация с RulesViewModel.Text в обе стороны,
    /// подсветка Lua, автодополнение API, переход к строке и подсветка ошибки.
    /// </summary>
    private void Setup(RulesViewModel model)
    {
        rules = model;
        ruleEditor.SyntaxHighlighting = LuaHighlighting.Get();
        ruleEditor.Options.ConvertTabsToSpaces = true;
        ruleEditor.Options.IndentationSize = 2;
        ruleEditor.Options.HighlightCurrentLine = true;
        ruleEditor.Options.EnableHyperlinks = false;
        ruleEditor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x7E, 0x57, 0xC2));
        ruleEditor.TextArea.Caret.CaretBrush = Brushes.White;
        ruleEditor.Text = model.Text;
        RuleCompletion.Attach(ruleEditor);
        ruleEditor.TextArea.TextView.LineTransformers.Add(new RuleErrorHighlight(() => model.ErrorLine));

        ruleEditor.TextChanged += (_, _) =>
        {
            if (syncing) return;
            syncing = true;
            model.Text = ruleEditor.Text;
            syncing = false;
        };
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RulesViewModel.ErrorLine)) ruleEditor.TextArea.TextView.Redraw();
            if (e.PropertyName != nameof(RulesViewModel.Text) || syncing || ruleEditor.Text == model.Text) return;
            syncing = true;
            if (model.IsLoadingText)
            {
                ruleEditor.Text = model.Text;
                ruleEditor.ScrollToHome();
            }
            else ReplaceChanged(model.Text);
            syncing = false;
        };
        model.GoToLineRequested += (line, focus) =>
        {
            var document = ruleEditor.Document;
            var target = document.GetLineByNumber(Math.Clamp(line, 1, document.LineCount));
            ruleEditor.ScrollToLine(target.LineNumber);
            ruleEditor.Select(target.Offset, target.Length);
            if (focus) ruleEditor.Focus();
        };
    }

    /// <summary>Правка из полей свойств: заменяется только изменённое место, поэтому Ctrl+Z и прокрутка сохраняются.</summary>
    private void ReplaceChanged(string text)
    {
        var old = ruleEditor.Text;
        var limit = Math.Min(old.Length, text.Length);
        var start = 0;
        while (start < limit && old[start] == text[start]) start++;
        var end = 0;
        while (end < limit - start && old[old.Length - 1 - end] == text[text.Length - 1 - end]) end++;
        ruleEditor.Document.Replace(start, old.Length - start - end, text[start..^end]);
    }

    private void OpenHelp(object sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.HelpCommand.Execute(null);

    // ================================================================== дерево

    private void FolderClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RuleTreeRow row }) rules?.ToggleFolderCommand.Execute(row);
    }

    private void RuleToggle(object sender, RoutedEventArgs e)
    {
        if (rules is null || sender is not FrameworkElement { DataContext: RuleTreeRow { File: { } file } }) return;
        rules.SelectedFile = file;
        if (rules.SelectedFile == file) rules.ToggleEnabledCommand.Execute(null);
    }

    private void TreeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (tree.SelectedItem is { } item) tree.ScrollIntoView(item);
    }

    /// <summary>Меню действует на открытый скрипт, поэтому на папке не открывается.</summary>
    private void TreeMenu(object sender, ContextMenuEventArgs e)
    {
        if (rules is not { SelectedRow.IsFolder: false }) e.Handled = true;
        else tree.ContextMenu!.DataContext = rules;
    }

    private void ScriptMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.DataContext = rules;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }

    /// <summary>← и → сворачивают и раскрывают папку, Enter и пробел переключают.</summary>
    private void TreeKeyDown(object sender, KeyEventArgs e)
    {
        if (rules?.SelectedRow is not { IsFolder: true } row) return;
        if (e.Key is not (Key.Enter or Key.Space) && !(e.Key == Key.Left && row.IsExpanded) && !(e.Key == Key.Right && !row.IsExpanded)) return;
        e.Handled = true;
        rules.ToggleFolderCommand.Execute(row);
        FocusSelected();
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Down || tree.Items.Count == 0) return;
        e.Handled = true;
        if (tree.SelectedItem is null) tree.SelectedIndex = 0;
        FocusSelected();
    }

    /// <summary>Строки дерева заменяются целиком: вернуть фокус на выделенную, когда она нарисована.</summary>
    private void FocusSelected() => Dispatcher.InvokeAsync(() =>
        (tree.ItemContainerGenerator.ContainerFromItem(tree.SelectedItem) as ListBoxItem)?.Focus(), DispatcherPriority.Loaded);
}
