using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;

namespace Tools.C4Gen.Desktop;

/// <summary>
/// Запуск и необработанные ошибки. Ошибка при старте (ресурсы App.xaml, главное окно, модель представления) раньше
/// гасила процесс без сообщения; теперь любая ошибка пишется в %AppData%\c4gen\crash.log и показывается окном.
/// </summary>
public partial class App : Application
{
    private readonly bool interactive;

    public App() : this(true) { }

    // Вне интерактивного запуска ошибки должен получить вызывающий процесс без модального окна.
    internal App(bool interactive)
    {
        this.interactive = interactive;
        if (!interactive) return;
        // до InitializeComponent: ошибка в ресурсах App.xaml тоже попадёт в журнал
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteLog(e.Exception, "фоновая задача");
            e.SetObserved();
        };
        DispatcherUnhandledException += OnUnhandled;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!interactive) return;
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            Report(ex, fatal: true);
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        // главное окно не открылось — без него приложение висело бы невидимым процессом
        Report(e.Exception, fatal: MainWindow is not { IsLoaded: true });
    }

    private static int reporting;

    private static void Report(Exception? ex, bool fatal)
    {
        if (ex is null) return;
        var log = WriteLog(ex, fatal ? "запуск остановлен" : "ошибка");
        // ошибка внутри показа ошибки — не зацикливаться
        if (Interlocked.Exchange(ref reporting, 1) == 1) return;
        try
        {
            var text = Describe(ex) + (log is null ? "" : $"\n\nПодробно: {log}");
            if (fatal) text += "\n\nc4gen будет закрыт.";
            MessageBox.Show(text, "c4gen — ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception)
        {
            // окно сообщения не открылось — остаётся журнал
        }
        finally
        {
            Interlocked.Exchange(ref reporting, 0);
        }
        if (!fatal) return;
        if (Current is { } app) app.Dispatcher.InvokeAsync(() => app.Shutdown(1));
        else Environment.Exit(1);
    }

    /// <summary>Цепочка сообщений без обёрток XAML и рефлексии: что именно упало и где (файл XAML, строка).</summary>
    private static string Describe(Exception ex)
    {
        var lines = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is TargetInvocationException) continue;
            var line = e.Message;
            if (e is XamlParseException { LineNumber: > 0 } xaml) line += $" (XAML, строка {xaml.LineNumber}, позиция {xaml.LinePosition})";
            if (!lines.Contains(line)) lines.Add(line);
        }
        return string.Join("\n→ ", lines);
    }

    /// <returns>Путь к журналу или null, если записать не удалось.</returns>
    private static string? WriteLog(Exception ex, string what)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "c4gen");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "crash.log");
            var version = typeof(App).Assembly.GetName().Version?.ToString() ?? "";
            File.AppendAllText(path, $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} · c4gen {version} · {what}\n{ex}\n\n", new UTF8Encoding(false));
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
