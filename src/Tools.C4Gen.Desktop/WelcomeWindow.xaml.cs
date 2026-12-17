using System.Windows;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop;

public partial class WelcomeWindow : Window
{
    public WelcomeWindow(WelcomeViewModel vm)
    {
        InitializeComponent();
        Views.ChromeHelper.Attach(this, titleBar, root);
        DataContext = vm;
        vm.CloseRequested += Close;
    }
}
