using System.Windows;
using System.Windows.Media;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Desktop.Views;

internal partial class RuleNameDialog : Window
{
    public string RuleName => RuleNames.Normalize(fileName.Text);
    public string? TemplateKey => templates.SelectedIndex > 0 ? RuleRunner.Templates[templates.SelectedIndex - 1] : null;

    public RuleNameDialog(string title, string action, string initial, bool create, Func<string, string?> validate)
    {
        InitializeComponent();
        Owner = Application.Current.MainWindow;
        Title = title;
        accept.Content = action;
        accept.Click += (_, _) => DialogResult = true;
        if (create)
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
            var problem = validate(RuleName);
            feedback.Text = problem ?? $"{RuleName}.lua — имя свободно";
            feedback.Foreground = (Brush)FindResource(problem is null ? "C.StatusOk" : "C.Error");
            accept.IsEnabled = problem is null;
        }
        fileName.Text = initial;
        fileName.TextChanged += (_, _) => Check();
        Check();
        Loaded += (_, _) => { fileName.Focus(); fileName.SelectAll(); };
    }
}
