using System.Windows;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop;

/// <summary>Одно окно справки на приложение; повторный вызов открывает нужный раздел в нём же.</summary>
public partial class HelpWindow : Window
{
    private static HelpWindow? instance;
    private readonly HelpViewModel vm;

    /// <summary>Открытое окно справки (для VisualChecks).</summary>
    internal static HelpWindow? Current => instance;

    internal HelpViewModel ViewModel => vm;

    private HelpWindow(Action<Uri> appNavigate)
    {
        InitializeComponent();
        Views.ChromeHelper.Attach(this, titleBar, root);
        vm = new HelpViewModel(uri =>
        {
            // c4gen:help/<тема> — внутри справки; остальное — приложению
            if (uri.Scheme == "c4gen" && Uri.UnescapeDataString(uri.AbsolutePath).StartsWith("help/", StringComparison.Ordinal))
                vm!.Open(Uri.UnescapeDataString(uri.AbsolutePath)[5..]);
            else
                appNavigate(uri);
        });
        DataContext = vm;
        Closed += (_, _) => instance = null;
    }

    public static void ShowTopic(string? topic, Action<Uri> appNavigate)
    {
        instance ??= new HelpWindow(appNavigate) { Owner = Application.Current.MainWindow };
        if (topic is not null) instance.vm.Open(topic);
        instance.Show();
        if (instance.WindowState == WindowState.Minimized) instance.WindowState = WindowState.Normal;
        instance.Activate();
    }
}
