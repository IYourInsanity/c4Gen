using System.Windows;
using System.Windows.Media;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Desktop.Views;

internal partial class RuleNameDialog : Window
{
    public string RuleName => RuleNames.Normalize(fileName.Text);
    public string? TemplateKey => templates.SelectedIndex > 0 ? RuleRunner.Templates[templates.SelectedIndex - 1] : null;

    public string Folder => RuleNames.NormalizeFolder(folders.Text ?? "");

    /// <param name="initial">null — имя не спрашивать (перенос).</param>
    /// <param name="folder">null — папку не спрашивать (имя в той же папке).</param>
    /// <param name="validate">Имя и папка → что не так или null.</param>
    public RuleNameDialog(string title, string action, string? initial, string? folder, IReadOnlyList<string> existing, Func<string, string, string?> validate)
    {
        InitializeComponent();
        Owner = Application.Current.MainWindow;
        Title = title;
        accept.Content = action;
        accept.Click += (_, _) => DialogResult = true;
        namePanel.Visibility = initial is null ? Visibility.Collapsed : Visibility.Visible;
        folderPanel.Visibility = folder is null ? Visibility.Collapsed : Visibility.Visible;
        folders.ItemsSource = existing.Where(f => f.Length > 0).ToList();
        folders.Text = folder ?? "";
        if (initial is not null && folder is not null)
        {
            var choices = new Dictionary<string, string> { ["пустое"] = "Начать с просмотра видов фактов через show()" };
            foreach (var key in RuleRunner.Templates)
                choices[key] = RuleRunner.Template(key, "").Split('\n')[0].TrimStart('-', ' ').TrimEnd();
            templates.ItemsSource = choices;
            templates.SelectedIndex = 0;
        }
        else templates.Visibility = Visibility.Collapsed;

        void Check()
        {
            var problem = validate(RuleName, Folder);
            feedback.Text = problem ?? (initial is null ? (Folder.Length == 0 ? "В папку правил" : $"В папку {Folder}") : $"{(Folder.Length == 0 ? "" : Folder + "/")}{RuleName}.lua — имя свободно");
            feedback.Foreground = (Brush)FindResource(problem is null ? "C.StatusOk" : "C.Error");
            accept.IsEnabled = problem is null;
        }
        fileName.Text = initial ?? "";
        fileName.TextChanged += (_, _) => Check();
        folders.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new System.Windows.Controls.TextChangedEventHandler((_, _) => Check()));
        Check();
        Loaded += (_, _) =>
        {
            if (initial is null) folders.Focus();
            else
            {
                fileName.Focus();
                fileName.SelectAll();
            }
        };
    }
}
