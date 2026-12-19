using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Tools.C4Gen.Desktop.Editor;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop.Views;

public partial class ViewsEditor : UserControl
{
    public ViewsEditor() => InitializeComponent();

    private MainViewModel? Main => Window.GetWindow(this)?.DataContext as MainViewModel;

    private void Attach(object sender, RoutedEventArgs e) => Refresh();

    private void OnNodeChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded) Refresh();
    }

    private void Refresh()
    {
        if (DataContext is ViewsNode node && Main is { } vm) node.Attach(vm.Result, vm.Preview.Views);
    }

    private async void OpenView(object sender, RoutedEventArgs e)
    {
        if (Main is not { } vm || vm.Result is null) return;
        var id = sender is Button { DataContext: Services.LikeC4View view } ? view.Id
            : (DataContext as ViewsNode)?.Id;
        if (string.IsNullOrEmpty(id)) return;
        vm.Nav.Open(NavPage.Schema);
        await vm.Preview.ShowViewAsync(id);
    }

    private static void Add(ComboBox input)
    {
        if (input.DataContext is not SchemeTerms terms) return;
        terms.Add(input.Text);
        input.SelectedIndex = -1;
        input.Text = "";
    }

    private void AddTerm(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ComboBox input }) Add(input);
    }

    private void TermKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not ComboBox input) return;
        Add(input);
        e.Handled = true;
    }

    private void SearchSubmitted(object sender, RoutedEventArgs e)
    {
        if (sender is ElementPicker { DataContext: SchemeTerms terms } && e is ElementSubmittedEventArgs added) terms.Add(added.Id);
    }

    private void AddSearch(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ElementPicker picker }) picker.Submit();
    }

    private void RemoveTerm(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SchemeTerms terms, DataContext: string value }) terms.Remove(value);
    }
}
