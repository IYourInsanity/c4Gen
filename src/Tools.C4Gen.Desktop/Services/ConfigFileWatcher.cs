using System.IO;
using System.Windows.Threading;

namespace Tools.C4Gen.Desktop.Services;

/// <summary>
/// Слежение за c4gen.json (v53, И2): файл правят снаружи — VS Code, git, <c>c4gen scaffold --write</c>. Следит за папкой файла,
/// а не за файлом: VS Code сохраняет через временный файл и переименование, git — удалением и созданием, одно событие
/// «Changed» этого не ловит. События с паузой 300 мс (каждое перезапускает её), потом читается текст: <see cref="IOException"/> —
/// до трёх повторов через 100 мс. Сюда приходит и своя запись — отличать её от чужой (текст совпал с сохранённым) должен
/// получатель. Запасной путь для сетевых дисков и пропущенных событий — <see cref="Check"/> (окно стало активным).
/// </summary>
public sealed class ConfigFileWatcher : IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(300);
    private const int ReadAttempts = 3;
    private static readonly TimeSpan ReadRetry = TimeSpan.FromMilliseconds(100);

    private readonly Action<string?> changed;
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer timer;
    private FileSystemWatcher? watcher;
    private string path = "";
    private bool disposed;

    /// <param name="changed">Файл прочитан после паузы: текст; null — файла нет. Вызывается в потоке окна.</param>
    public ConfigFileWatcher(Action<string?> changed)
    {
        this.changed = changed;
        dispatcher = Dispatcher.CurrentDispatcher;
        timer = new DispatcherTimer(Pause, DispatcherPriority.Background, (_, _) => OnTick(), dispatcher);
        timer.Stop();
    }

    /// <summary>Следить за другим файлом (другой профиль, другой путь); пусто — не следить.</summary>
    public void Watch(string configPath)
    {
        StopWatcher();
        timer.Stop();
        path = configPath.Length > 0 ? System.IO.Path.GetFullPath(configPath) : "";
        if (path.Length == 0 || disposed) return;
        var folder = System.IO.Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;   // папки нет — останется запасной путь
        try
        {
            // без Filter: при переименовании фильтр смотрит по-разному на старое и новое имя, имя проверяется ниже
            var created = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            created.Changed += OnFileEvent;
            created.Created += OnFileEvent;
            created.Deleted += OnFileEvent;
            created.Renamed += OnRenamed;
            created.Error += (_, _) => Poke();   // переполнение буфера — события потеряны: прочитать файл сразу
            created.EnableRaisingEvents = true;
            watcher = created;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            watcher = null;   // сетевой путь без уведомлений и подобное — остаётся запасной путь
        }
    }

    /// <summary>Запасной путь (окно стало активным): прочитать файл сейчас, без паузы.</summary>
    public void Check()
    {
        if (path.Length == 0 || disposed) return;
        timer.Stop();
        OnTick();
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (IsOurs(e.Name)) Poke();
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        // новое имя — наш файл (временный → c4gen.json); старое — наш файл ушёл (c4gen.json → .bak)
        if (IsOurs(e.Name) || IsOurs(e.OldName)) Poke();
    }

    private bool IsOurs(string? name) =>
        name is { Length: > 0 } && string.Equals(name, System.IO.Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);

    /// <summary>Событие пришло в потоке пула: перезапустить паузу в потоке окна.</summary>
    private void Poke()
    {
        if (disposed) return;
        dispatcher.InvokeAsync(() =>
        {
            if (disposed || path.Length == 0) return;
            timer.Stop();
            timer.Start();
        });
    }

    private async void OnTick()
    {
        timer.Stop();
        var file = path;
        if (file.Length == 0 || disposed) return;
        try
        {
            string? text = null;
            var exists = false;
            for (var attempt = 1; attempt <= ReadAttempts; attempt++)
            {
                try
                {
                    exists = File.Exists(file);
                    text = exists ? File.ReadAllText(file) : null;
                    break;
                }
                catch (IOException) when (attempt < ReadAttempts)
                {
                    await Task.Delay(ReadRetry);   // файл занят тем, кто его пишет
                }
            }
            // за время ожидания файл сменили (другой профиль) или окно закрыли
            if (disposed || file != path) return;
            changed(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // файл не прочитался за три попытки: следующее событие или активация окна попробуют снова
        }
    }

    private void StopWatcher()
    {
        if (watcher is null) return;
        watcher.EnableRaisingEvents = false;
        watcher.Dispose();
        watcher = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        StopWatcher();
    }
}
