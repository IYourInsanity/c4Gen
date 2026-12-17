using System.Windows;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop;

public partial class ConfigFixWindow : Window
{
    public ConfigFixWindow(ConfigFixViewModel vm)
    {
        InitializeComponent();
        Views.ChromeHelper.Attach(this, titleBar, root);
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
}
