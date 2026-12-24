using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop.Views;

public partial class RulesView : UserControl
{
    private RulesViewModel? rules;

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
        Connect(ruleEditor, model, nameof(RulesViewModel.Text), () => model.Text, text => model.Text = text);
        RuleCompletion.Attach(ruleEditor);
        ruleEditor.TextArea.TextView.LineTransformers.Add(new RuleErrorHighlight(() => model.ErrorLine));
        Connect(structureEditor, model, nameof(RulesViewModel.StructureText), () => model.StructureText, text => model.StructureText = text);
        structureEditor.TextArea.TextView.LineTransformers.Add(new TemplateMarks());

        void ShowTab()
        {
            // Hidden, а не Collapsed: у скрытого редактора остаётся размер, и переход к строке работает сразу
            ruleEditor.Visibility = model.EditorTab == 0 ? Visibility.Visible : Visibility.Hidden;
            structureEditor.Visibility = model.EditorTab == 1 ? Visibility.Visible : Visibility.Hidden;
        }
        void ShowLanguage() => structureEditor.SyntaxHighlighting = CodeHighlighting.For(model.StructureFile);
        ShowTab();
        ShowLanguage();
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RulesViewModel.ErrorLine)) ruleEditor.TextArea.TextView.Redraw();
            if (e.PropertyName == nameof(RulesViewModel.EditorTab)) ShowTab();
            if (e.PropertyName == nameof(RulesViewModel.StructurePath)) ShowLanguage();
        };
        model.TreeUpdated += RestoreSelection;
        model.GoToLineRequested += (line, focus) =>
        {
            var editor = model.EditorTab == 1 ? structureEditor : ruleEditor;
            var document = editor.Document;
            var target = document.GetLineByNumber(Math.Clamp(line, 1, document.LineCount));
            editor.ScrollToLine(target.LineNumber);
            editor.Select(target.Offset, target.Length);
            if (focus) editor.Focus();
        };
    }

    private static void Connect(TextEditor editor, RulesViewModel model, string property, Func<string> get, Action<string> set)
    {
        var syncing = false;
        editor.Options.ConvertTabsToSpaces = true;
        editor.Options.IndentationSize = 2;
        editor.Options.HighlightCurrentLine = true;
        editor.Options.EnableHyperlinks = false;
        editor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x7E, 0x57, 0xC2));
        editor.TextArea.Caret.CaretBrush = Brushes.White;
        editor.Text = get();
        editor.TextChanged += (_, _) =>
        {
            if (syncing) return;
            syncing = true;
            set(editor.Text);
            syncing = false;
        };
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != property || syncing || editor.Text == get()) return;
            syncing = true;
            if (model.IsLoadingText)
            {
                editor.Text = get();
                editor.ScrollToHome();
            }
            else ReplaceChanged(editor, get());
            syncing = false;
        };
    }

    /// <summary>Правка из полей свойств: заменяется только изменённое место, поэтому Ctrl+Z и прокрутка сохраняются.</summary>
    private static void ReplaceChanged(TextEditor editor, string text)
    {
        var old = editor.Text;
        var limit = Math.Min(old.Length, text.Length);
        var start = 0;
        while (start < limit && old[start] == text[start]) start++;
        var end = 0;
        while (end < limit - start && old[old.Length - 1 - end] == text[text.Length - 1 - end]) end++;
        editor.Document.Replace(start, old.Length - start - end, text[start..^end]);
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

    private bool restoring;

    private void TreeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (rules is null || rules.IsUpdatingTree || restoring) return;
        rules.PickedKeys = tree.SelectedItems.OfType<RuleTreeRow>().Select(r => r.Key).ToHashSet();
        if (tree.SelectedItems.Count == 1) tree.ScrollIntoView(tree.SelectedItem);
    }

    /// <summary>Строки заменены или группу сняли: выделение списка — по ключам строк.</summary>
    private void RestoreSelection()
    {
        if (rules is null) return;
        restoring = true;
        try
        {
            if (rules.PickedKeys.Count > 1)
            {
                foreach (var row in rules.Rows)
                    if (rules.PickedKeys.Contains(row.Key) && !tree.SelectedItems.Contains(row)) tree.SelectedItems.Add(row);
            }
            else if (tree.SelectedItems.Count > 1)
            {
                // SelectedItem уже равен открытой строке, повторное присваивание группу не снимет: убираем остальные
                foreach (var row in tree.SelectedItems.OfType<RuleTreeRow>().Where(r => r != rules.SelectedRow).ToList()) tree.SelectedItems.Remove(row);
            }
        }
        finally
        {
            restoring = false;
        }
    }

    /// <summary>Меню действует на скрипты, поэтому на папке не открывается.</summary>
    private void TreeMenu(object sender, ContextMenuEventArgs e)
    {
        if (rules is not { HasPicked: true } and not { SelectedRow.IsFolder: false }) e.Handled = true;
        else tree.ContextMenu!.DataContext = rules;
    }

    private void ScriptMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.DataContext = rules;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }

    /// <summary>
    /// На папке ← и → сворачивают и раскрывают, Enter и пробел переключают. На скриптах — F2, Del, Ctrl+D; Ctrl+Z отменяет операцию с файлами.
    /// </summary>
    private void TreeKeyDown(object sender, KeyEventArgs e)
    {
        if (rules is null) return;
        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.Z && modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            rules.UndoCommand.Execute(null);
            FocusSelected();
            return;
        }
        if (e.Key == Key.Escape && rules.HasPicked)
        {
            e.Handled = true;
            rules.ClearPickedCommand.Execute(null);
            return;
        }
        var command = e.Key switch
        {
            Key.Delete when modifiers == ModifierKeys.None => rules.DeleteCommand,
            Key.F2 when modifiers == ModifierKeys.None => rules.RenameCommand,
            Key.D when modifiers == ModifierKeys.Control => rules.DuplicateCommand,
            _ => null,
        };
        var folder = rules.HasPicked ? null : rules.SelectedRow is { IsFolder: true } row ? row : null;
        if (command is not null)
        {
            e.Handled = true;
            if (folder is not null) return; // открытый скрипт сейчас не выделен — его не трогаем
            command.Execute(null);
            FocusSelected();
            return;
        }
        if (folder is null || modifiers != ModifierKeys.None) return;
        if (e.Key is not (Key.Enter or Key.Space) && !(e.Key == Key.Left && folder.IsExpanded) && !(e.Key == Key.Right && !folder.IsExpanded)) return;
        e.Handled = true;
        rules.ToggleFolderCommand.Execute(folder);
        FocusSelected();
    }

    // ================================================================== перетаскивание на папку

    private const string DragFormat = "c4gen.scripts";
    private Point dragStart;
    private RuleTreeRow? dragRow;
    /// <summary>Нажали на строку выделенной группы: одиночным выбор станет, только если её не потащили.</summary>
    private bool keepsGroup;
    private ListBoxItem? dropItem;
    private IReadOnlyList<RuleFileRow> dragged = [];

    private static T? Parent<T>(object? source) where T : DependencyObject
    {
        var element = source as DependencyObject;
        while (element is not null and not T)
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        return element as T;
    }

    private static RuleTreeRow? RowOf(object? source) => Parent<ListBoxItem>(source)?.DataContext as RuleTreeRow;

    private void TreeMouseDown(object sender, MouseButtonEventArgs e)
    {
        dragRow = null;
        keepsGroup = false;
        if (rules is null || Parent<System.Windows.Controls.Primitives.ToggleButton>(e.OriginalSource) is not null || RowOf(e.OriginalSource) is not { File: not null } row) return;
        dragRow = row;
        dragStart = e.GetPosition(tree);
        if (!rules.HasPicked || Keyboard.Modifiers != ModifierKeys.None || !rules.PickedKeys.Contains(row.Key)) return;
        keepsGroup = true;
        e.Handled = true; // иначе список снимет выделение до перетаскивания
    }

    private void TreeMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (keepsGroup && rules is not null && dragRow is { } row)
        {
            if (row == rules.SelectedRow) rules.ClearPickedCommand.Execute(null);
            else rules.SelectedRow = row;
        }
        dragRow = null;
        keepsGroup = false;
    }

    private void TreeMouseMove(object sender, MouseEventArgs e)
    {
        if (rules is null || dragRow is not { File: { } file } row || e.LeftButton != MouseButtonState.Pressed || rules.GroupIndex != 0) return;
        var shift = e.GetPosition(tree) - dragStart;
        if (Math.Abs(shift.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(shift.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        dragged = rules.HasPicked && rules.PickedKeys.Contains(row.Key) ? rules.Picked : new[] { file };
        dragRow = null;
        keepsGroup = false;
        DragDrop.DoDragDrop(tree, new DataObject(DragFormat, ""), DragDropEffects.Move);
        dragged = [];
        Mark(null);
    }

    private void TreeDragOver(object sender, DragEventArgs e)
    {
        var accepted = dragged.Count > 0 && e.Data.GetDataPresent(DragFormat) && rules is { GroupIndex: 0 };
        e.Effects = accepted ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        Mark(accepted ? FolderItem(e.OriginalSource) : null);
    }

    private void TreeDragLeave(object sender, DragEventArgs e) => Mark(null);

    private void TreeDrop(object sender, DragEventArgs e)
    {
        Mark(null);
        if (rules is null || dragged.Count == 0 || !e.Data.GetDataPresent(DragFormat)) return;
        var files = dragged;
        e.Handled = true;
        var folder = RowOf(e.OriginalSource)?.Folder ?? "";
        // после выхода из перетаскивания: операция может показать сообщение
        Dispatcher.InvokeAsync(() => rules.MoveFiles(files, folder));
    }

    /// <summary>Строка папки, куда попадёт файл: сама папка или папка строки под курсором.</summary>
    private ListBoxItem? FolderItem(object source)
    {
        var folder = RowOf(source)?.Folder;
        return string.IsNullOrEmpty(folder) || rules?.Rows.FirstOrDefault(r => r.IsFolder && r.Folder == folder) is not { } row
            ? null : tree.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem;
    }

    private void Mark(ListBoxItem? item)
    {
        if (item == dropItem) return;
        if (dropItem is not null) dropItem.Tag = null;
        dropItem = item;
        if (item is not null) item.Tag = "drop";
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
