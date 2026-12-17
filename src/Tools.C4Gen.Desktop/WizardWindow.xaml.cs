using System.Windows;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop;

public partial class WizardWindow : Window
{
    private readonly WizardViewModel vm;
    private readonly Action<Uri> navigate;

    public WizardWindow(WizardViewModel vm, Action<Uri> navigate)
    {
        InitializeComponent();
        Views.ChromeHelper.Attach(this, titleBar, root);
        this.vm = vm;
        this.navigate = navigate;
        DataContext = vm;
        vm.CloseRequested += ok =>
        {
            // окно открыто через ShowDialog: DialogResult закрывает его сам
            try
            {
                DialogResult = ok;
            }
            catch (InvalidOperationException)
            {
                Close();
            }
        };
    }

    public WizardViewModel ViewModel => vm;

    private static readonly string[] StepTopics = ["01-start", "06-systems", "11-problems", "13-ci"];

    private void OnHelp(object sender, RoutedEventArgs e) => HelpWindow.ShowTopic(StepTopics[vm.Step], navigate);
}
