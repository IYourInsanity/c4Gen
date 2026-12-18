using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>
/// Вкладка «Схема»: LikeC4 внутри окна (WebView2).
/// Режим live — свой сервер `likec4 start` с горячим обновлением; static — `likec4 build` в папку модели
/// и показ файлов напрямую (нет сервера, порта и висящих процессов).
/// Запуск идёт по этапам, у каждого свой тайм-аут и понятная ошибка вместо вечного «Запуск…».
/// </summary>
public sealed partial class PreviewViewModel : ObservableObject, IDisposable
{
    /// <summary>Имя «хоста», под которым WebView2 показывает статическую сборку.</summary>
    public const string StaticHost = "c4gen.preview";

    private readonly AppSettings settings;
    private readonly Action<string> log;
    private readonly LikeC4Server server = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private CancellationTokenSource? work;
    private bool siteReady;
    private string? siteDir;

    public PreviewViewModel(AppSettings settings, Action<string> log)
    {
        this.settings = settings;
        this.log = log;
        server.Log += line => Ui(() => log(line));
        server.Exited += code => Ui(() =>
        {
            if (IsStarting) return;
            HasError = true;
            State = $"Сервер LikeC4 остановился (код {code}) — «Перезапустить» или см. «Журнал»";
            OnPropertyChanged(nameof(IsRunning));
        });
    }

    private static void Ui(Action action) => System.Windows.Application.Current?.Dispatcher.InvokeAsync(action);

    public ObservableCollection<LikeC4View> Views { get; } = [];

    [ObservableProperty]
    private LikeC4View? selectedView;

    [ObservableProperty]
    private Uri? address;

    [ObservableProperty]
    private string state = "Сервер не запущен";

    [ObservableProperty]
    private bool isStarting;

    [ObservableProperty]
    private bool hasError;

    /// <summary>Этап запуска: 1 — Node.js, 2 — LikeC4, 3 — сервер/сборка, 4 — страница.</summary>
    [ObservableProperty]
    private int stage;

    public bool IsStatic => string.Equals(settings.LikeC4Mode, "static", StringComparison.OrdinalIgnoreCase);

    /// <summary>Есть что показывать: живой сервер или готовая статическая сборка.</summary>
    public bool IsRunning => IsStatic ? siteReady : server.IsRunning;

    public string ModeLabel => IsStatic ? "статическая сборка" : "живой сервер";

    /// <summary>Папка модели текущего результата.</summary>
    public string? ModelDir { get; private set; }

    /// <summary>Перезагрузить страницу WebView2.</summary>
    public event Action? ReloadRequested;

    /// <summary>Показать папку статической сборки под <see cref="StaticHost"/> (окно ставит WebView2 и ждёт).</summary>
    public Func<string, Task>? MapFolder { get; set; }

    /// <summary>Новая модель (после генерации или смены профиля): перечитать вью и обновить схему.</summary>
    public void SetModel(string? outDir, bool changed = true)
    {
        var sameDir = outDir is not null && string.Equals(ModelDir, outDir, StringComparison.OrdinalIgnoreCase);
        if (!sameDir)
        {
            Views.Clear();
            tree = new();
            SelectedView = null;
            Search = "";
        }
        ModelDir = outDir;
        if (!sameDir || changed || Views.Count == 0) ReadViews();
        if (outDir is null)
        {
            Stop();
            return;
        }
        if (!IsRunning) return;
        if (sameDir)
        {
            if (changed) _ = RefreshAfterGenerationAsync();
        }
        else _ = StartAsync();
    }

    private ViewTree tree = new();
    private CancellationTokenSource? indexing;
    public event Action<Uri>? NavigateRequested;
    public List<ViewBranch> Roots => tree.Roots;
    public bool NoMatches => Roots.Count == 0;
    [ObservableProperty] private string search = "";
    [ObservableProperty] private ViewBranch[] crumbs = [];
    [ObservableProperty] private string searchHint = "Поиск по названию и id";
    private Uri Root => IsStatic ? new Uri($"https://{StaticHost}/index.html") : server.Url ?? new Uri("http://localhost/");

    private void RefreshPage()
    {
        if (Address is not null && ViewNavigation.Read(Root, Address, IsStatic) == SelectedView?.Id) ReloadRequested?.Invoke();
        else Navigate(ViewUri(SelectedView?.Id));
        _ = IndexAsync();
    }

    private void ReadViews()
    {
        indexing?.Cancel();
        ReplaceViews(ModelDir is null ? [] : LikeC4Server.ReadViews(ModelDir));
        SearchHint = "Поиск по названию и id";
    }

    private void ReplaceViews(IEnumerable<LikeC4View> items)
    {
        var previous = SelectedView?.Id;
        Views.Clear();
        foreach (var view in items) Views.Add(view);
        SelectedView = Views.FirstOrDefault(v => v.Id == previous) ?? Views.FirstOrDefault(v => v.Id == "index") ?? Views.FirstOrDefault();
        BuildTree();
    }

    partial void OnSearchChanged(string value) => BuildTree();

    private void BuildTree()
    {
        tree.Build(Views, Search);
        if (tree.Find(SelectedView?.Id) is { } node)
        {
            node.Reveal();
            Crumbs = node.Path.ToArray();
        }
        else if (SelectedView is null) Crumbs = [];
        else if (Crumbs.LastOrDefault()?.View?.Id != SelectedView.Id)
        {
            var path = new ViewTree();
            path.Build([SelectedView], "");
            Crumbs = path.Find(SelectedView.Id)!.Path.ToArray();
        }
        OnPropertyChanged(nameof(Roots));
        OnPropertyChanged(nameof(NoMatches));
    }

    public void Select(LikeC4View view, bool fromPage = false)
    {
        var changed = SelectedView?.Id != view.Id;
        SelectedView = view;
        if (tree.Find(view.Id) is null) Search = "";
        if (tree.Find(view.Id) is { } node)
        {
            node.Reveal();
            Crumbs = node.Path.ToArray();
        }
        if (changed && !fromPage && IsRunning && !IsStarting) Navigate(ViewUri(view.Id));
    }

    private Uri ViewUri(string? id) => ViewNavigation.Open(Root, id, IsStatic);

    private void Navigate(Uri page)
    {
        Address = page;
        NavigateRequested?.Invoke(page);
    }

    public bool AcceptPage(Uri page)
    {
        if (!IsRunning || ViewNavigation.Read(Root, page, IsStatic) is not { } id) return false;
        if (Views.FirstOrDefault(v => v.Id == id) is not { } view) return true;
        Address = page;
        Select(view, fromPage: true);
        return true;
    }

    // Состав вида определяет LikeC4. При своей команде или старом CLI остаётся каталог из .c4.
    private async Task IndexAsync()
    {
        if (ModelDir is not { } directory || !string.IsNullOrWhiteSpace(settings.LikeC4Command)
            || LikeC4Runtime.BinScript is not { } script) return;
        indexing?.Cancel();
        using var source = new CancellationTokenSource();
        indexing = source;
        var file = Path.Combine(Path.GetTempPath(), $"c4gen-{Guid.NewGuid():N}.json");
        try
        {
            var (code, _) = await LikeC4Runtime.RunAsync("node",
                $"\"{script}\" export json --skip-layout -o \"{file}\" \"{directory}\"",
                directory, TimeSpan.FromMinutes(1), _ => { }, source.Token);
            if (code != 0) throw new InvalidOperationException($"likec4 export json ({code})");
            var items = await Task.Run(() => LikeC4View.FromExport(File.ReadAllText(file)), source.Token);
            if (source.IsCancellationRequested) return;
            var oldId = SelectedView?.Id;
            ReplaceViews(items);
            SearchHint = "Поиск по виду и элементам";
            if (SelectedView?.Id != oldId && IsRunning) Navigate(ViewUri(SelectedView?.Id));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log("Поиск по элементам недоступен. " + ex.Message); }
        finally
        {
            if (indexing == source) indexing = null;
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log(e.Message); }
        }
    }

    /// <summary>Открыть конкретный view (тепловая карта качества и т.п.): поднять предпросмотр и выбрать его.</summary>
    public async Task ShowViewAsync(params string[] ids)
    {
        if (Views.Count == 0) ReadViews();
        await EnsureStartedAsync();
        if (ids.Select(id => Views.FirstOrDefault(v => v.Id == id)).FirstOrDefault(v => v is not null) is { } view) Select(view);
    }

    /// <summary>Открыли вкладку — поднять сервер/сборку, если ещё нет (после ошибки — только кнопкой).</summary>
    public Task EnsureStartedAsync() => IsRunning || IsStarting || HasError || ModelDir is null ? Task.CompletedTask : StartAsync();

    [RelayCommand]
    private async Task StartAsync()
    {
        if (ModelDir is null || !Directory.Exists(ModelDir)) return;
        work?.Cancel();
        var cts = work = new CancellationTokenSource();
        await gate.WaitAsync();
        IsStarting = true;
        HasError = false;
        try
        {
            server.Stop();
            siteReady = false;
            OnPropertyChanged(nameof(IsRunning));
            var launchBase = await PrepareAsync(cts.Token);
            if (IsStatic) await BuildStaticAsync(launchBase, cts.Token);
            else await StartLiveAsync(launchBase, cts.Token);

            Stage = 4;
            settings.FirstSteps.PreviewOpened = true;
            ProfileStore.Save(settings);
            Navigate(ViewUri(SelectedView?.Id));
            _ = IndexAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            HasError = true;
            State = ex.Message;
            log("Схема: " + ex.Message);
            server.Stop();
        }
        finally
        {
            IsStarting = false;
            gate.Release();
            OnPropertyChanged(nameof(IsRunning));
        }
    }

    /// <summary>
    /// Этапы 1–2: Node.js и свой LikeC4 (ставится один раз). Возвращает «как запускать CLI»:
    /// node + путь к скрипту, либо null для своей команды пользователя.
    /// </summary>
    private async Task<string?> PrepareAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(settings.LikeC4Command)) return null;

        Stage = 1;
        State = "Проверка Node.js…";
        var node = await LikeC4Runtime.NodeVersionAsync(ct)
                   ?? throw new InvalidOperationException("Node.js не найден. Установите LTS с nodejs.org и перезапустите c4gen.");
        if (int.TryParse(node.TrimStart('v').Split('.')[0], out var major) && major < 20)
            throw new InvalidOperationException($"Нужен Node.js 20 или новее, найден {node}.");

        Stage = 2;
        var script = LikeC4Runtime.BinScript;
        if (script is null)
        {
            State = $"Установка LikeC4 ({settings.LikeC4Version}) — один раз, около минуты…";
            await LikeC4Runtime.InstallAsync(settings.LikeC4Version, line => Ui(() => log(line)), ct);
            script = LikeC4Runtime.BinScript ?? throw new InvalidOperationException("LikeC4 установлен, но его CLI не найден.");
            log($"LikeC4 {LikeC4Runtime.InstalledVersion} установлен в {LikeC4Runtime.Folder}");
        }
        return script;
    }

    private async Task StartLiveAsync(string? script, CancellationToken ct)
    {
        Stage = 3;
        var port = LikeC4Runtime.FreePort();
        var launch = script is null
            ? new LikeC4Launch("cmd.exe", "/c " + Expand(settings.LikeC4Command, port), ModelDir!)
            : new LikeC4Launch("node", $"\"{script}\" start --port {port} \"{ModelDir}\"", ModelDir!);
        State = "Запуск сервера LikeC4…";
        server.Start(launch, ModelDir!);
        var url = await server.WaitReadyAsync(TimeSpan.FromSeconds(90), ct);
        State = $"Живой сервер · {url.Authority}" + (LikeC4Runtime.InstalledVersion is { } v && script is not null ? $" · LikeC4 {v}" : "");
    }

    private async Task BuildStaticAsync(string? script, CancellationToken ct)
    {
        if (script is null) throw new InvalidOperationException("Статический режим работает только со своим LikeC4 — очистите поле «Своя команда» в настройках.");
        Stage = 3;
        State = "Сборка схемы (likec4 build)…";
        var target = Path.Combine(ModelDir!, ".c4gen", "site");
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        var (code, _) = await LikeC4Runtime.RunAsync("node",
            $"\"{script}\" build -o \"{target}\" --base ./ --use-hash-history \"{ModelDir}\"",
            ModelDir!, TimeSpan.FromMinutes(5), line => Ui(() => log("likec4 build: " + line)), ct);
        if (code != 0 || !File.Exists(Path.Combine(target, "index.html")))
            throw new InvalidOperationException($"likec4 build завершился с кодом {code} — см. «Журнал».");
        siteDir = target;
        siteReady = true;
        if (MapFolder is not null) await MapFolder(target);
        State = $"Статическая сборка · {DateTime.Now:HH:mm:ss}";
    }

    private string Expand(string template, int port) => template.Replace("{dir}", ModelDir).Replace("{port}", port.ToString());

    /// <summary>
    /// После генерации: дождаться, пока .c4 перестанут меняться, дать серверу пересобрать модель,
    /// убедиться, что он отвечает, — и только потом перезагрузить страницу (иначе белый экран).
    /// </summary>
    private async Task RefreshAfterGenerationAsync()
    {
        if (IsStarting || ModelDir is null) return;
        if (IsStatic)
        {
            await StartAsync();
            return;
        }
        work?.Cancel();
        var ct = (work = new CancellationTokenSource()).Token;
        try
        {
            State = "Обновление схемы…";
            var last = LikeC4Server.Fingerprint(ModelDir);
            var stableSince = DateTime.UtcNow;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && DateTime.UtcNow - stableSince < TimeSpan.FromSeconds(1))
            {
                await Task.Delay(250, ct);
                var now = LikeC4Server.Fingerprint(ModelDir);
                if (now != last)
                {
                    last = now;
                    stableSince = DateTime.UtcNow;
                }
            }
            await Task.Delay(1500, ct);
            if (server.Url is { } url && !await LikeC4Server.RespondsAsync(url, ct))
            {
                await StartAsync();
                return;
            }
            State = $"Живой сервер · {server.Url?.Authority} · обновлено {DateTime.Now:HH:mm:ss}";
            RefreshPage();
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void Stop()
    {
        work?.Cancel();
        server.Stop();
        siteReady = false;
        HasError = false;
        Stage = 0;
        // WebView2 не принимает null в Source — показываем пустую страницу
        indexing?.Cancel();
        if (Address is not null) Navigate(new Uri("about:blank"));
        State = "Сервер остановлен";
        OnPropertyChanged(nameof(IsRunning));
    }

    [RelayCommand]
    private async Task RestartAsync()
    {
        Stop();
        await StartAsync();
    }

    [RelayCommand]
    private void Reload()
    {
        ReadViews();
        if (!IsRunning) return;
        if (IsStatic) _ = RestartAsync();
        else RefreshPage();
    }

    /// <summary>Переключить live/static и перезапустить.</summary>
    [RelayCommand]
    private async Task ToggleModeAsync()
    {
        settings.LikeC4Mode = IsStatic ? "live" : "static";
        ProfileStore.Save(settings);
        OnPropertyChanged(nameof(IsStatic));
        OnPropertyChanged(nameof(ModeLabel));
        await RestartAsync();
    }

    /// <summary>Переустановить LikeC4 (версия из настроек) и перезапустить.</summary>
    [RelayCommand]
    private async Task UpdateLikeC4Async()
    {
        Stop();
        IsStarting = true;
        try
        {
            State = $"Обновление LikeC4 до {settings.LikeC4Version}…";
            await LikeC4Runtime.InstallAsync(settings.LikeC4Version, line => Ui(() => log(line)), CancellationToken.None);
            log($"LikeC4 {LikeC4Runtime.InstalledVersion} установлен");
        }
        catch (Exception ex)
        {
            HasError = true;
            State = ex.Message;
            return;
        }
        finally
        {
            IsStarting = false;
        }
        if (ModelDir is not null) await StartAsync();
    }

    /// <summary>WebView2 сообщил, что страница пустая или её процесс упал.</summary>
    public void ReportBlankPage(int attempt)
    {
        State = attempt < 3 ? $"Страница пустая — перезагрузка ({attempt}/3)…" : "Схема не отрисовалась — «Перезапустить» или режим «статическая сборка»";
        if (attempt >= 3) HasError = true;
    }

    public void ReportRendered()
    {
        if (!HasError && !IsStarting && State.Contains("перезагрузка", StringComparison.Ordinal))
            State = IsStatic ? "Статическая сборка" : $"Живой сервер · {server.Url?.Authority}";
    }

    [RelayCommand]
    private void OpenInBrowser()
    {
        if (IsStatic && siteDir is not null) Shell.OpenFile(Path.Combine(siteDir, "index.html"));
        else if (Address is not null && Address.Scheme.StartsWith("http", StringComparison.Ordinal)) Shell.OpenUrl(Address.ToString());
    }

    [RelayCommand]
    private async Task ExportPngAsync()
    {
        if (ModelDir is null) return;
        var target = Path.Combine(ModelDir, ".c4gen", "png");
        State = "Экспорт PNG…";
        try
        {
            var script = LikeC4Runtime.BinScript;
            var (file, args) = script is null
                ? ("cmd.exe", $"/c npx --yes likec4 export png -o \"{target}\" \"{ModelDir}\"")
                : ("node", $"\"{script}\" export png -o \"{target}\" \"{ModelDir}\"");
            var (code, _) = await LikeC4Runtime.RunAsync(file, args, ModelDir, TimeSpan.FromMinutes(10), line => Ui(() => log("likec4 export: " + line)), CancellationToken.None);
            State = code == 0 ? $"PNG сохранены: {target}" : "Экспорт не удался — см. «Журнал» (для PNG LikeC4 нужен Playwright: npx playwright install chromium)";
            if (code == 0) Shell.OpenFolder(target);
        }
        catch (Exception ex)
        {
            State = "Экспорт не удался: " + ex.Message;
        }
    }

    public void Dispose()
    {
        work?.Cancel();
        indexing?.Cancel();
        server.Dispose();
    }
}
