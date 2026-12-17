using System.Windows;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop;

/// <summary>
/// «Переименовать везде» при смене id записи реестра или системы (0.7.18): места c4gen.json и файлы manual/*.c4 с флажками,
/// «Переименовать везде» и «Только здесь». Окно ничего не пишет — ответ читает вызывающий из <see cref="RenameViewModel.Everywhere"/>.
/// </summary>
public partial class RenameWindow : Window
{
    public RenameWindow(RenameViewModel vm)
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
