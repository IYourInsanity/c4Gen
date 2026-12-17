using System.Windows;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop;

/// <summary>
/// Правки c4gen.json снаружи при сохранении (v53): спорные ключи с выбором «моё / снаружи», «Сохранить», «Перечитать, мои правки
/// потерять», «Отмена». Окно ничего не пишет — ответ читает вызывающий из <see cref="ConfigMergeViewModel.Choice"/>.
/// </summary>
public partial class ConfigMergeWindow : Window
{
    public ConfigMergeWindow(ConfigMergeViewModel vm)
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
