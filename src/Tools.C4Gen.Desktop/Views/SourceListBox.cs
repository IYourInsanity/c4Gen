using System.Windows.Controls;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>Показывает выбранную запись и при добавлении в конец длинного списка.</summary>
public sealed class SourceListBox : ListBox
{
    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        if (SelectedItem is { } item) ScrollIntoView(item);
    }
}
