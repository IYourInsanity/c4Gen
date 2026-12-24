using System.IO;
using System.Windows;
using Microsoft.Win32;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>Окно «Файл из шаблона». Закрывается с DialogResult = true, когда файл создан.</summary>
internal partial class TemplateFileDialog : Window
{
    private readonly TemplateForm form;
    private readonly string rootDir;

    public TemplateFileDialog(TemplateForm form, string rootDir, string? template, bool exact)
    {
        InitializeComponent();
        this.form = form;
        this.rootDir = rootDir;
        Owner = Application.Current.MainWindow;
        DataContext = form;
        preview.Options.EnableHyperlinks = false;
        form.PropertyChanged += (_, _) =>
        {
            preview.SyntaxHighlighting = CodeHighlighting.For(form.FilePath);
            if (preview.Text != form.Text) preview.Text = form.Text;
        };
        Closing += (_, e) => e.Cancel = form.IsCreating;
        Loaded += async (_, _) => await form.LoadAsync(template, exact);
    }

    private async void Create(object sender, RoutedEventArgs e)
    {
        if (await form.CreateAsync()) DialogResult = true;
    }

    private void PickFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TemplateField field }) return;
        var dialog = new OpenFolderDialog { Title = "Папка проекта", InitialDirectory = rootDir };
        if (dialog.ShowDialog(this) != true) return;
        var relative = Path.GetRelativePath(rootDir, dialog.FolderName).Replace('\\', '/');
        if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            MessageBox.Show(this, "Выберите папку внутри профиля.", "c4gen", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // одно имя worker ищет по всему профилю, «./» указывает на саму папку
        field.Value = relative.Contains('/') ? relative : "./" + relative;
    }
}
