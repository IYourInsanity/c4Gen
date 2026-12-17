using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Система в мастере (шаг 2). Переименование видно во всех выпадающих списках сразу.</summary>
public sealed partial class WizardSystem : ObservableObject
{
    [ObservableProperty]
    private string title = "";

    public string? Id { get; init; }
}

/// <summary>Солюшен или фронт, который раскладывают по системам.</summary>
public sealed partial class WizardAssignment : ObservableObject
{
    public required string Name { get; init; }
    public required string Detail { get; init; }
    public required bool IsFrontend { get; init; }
    /// <summary>Полный путь солюшена — для источника в реестре.</summary>
    public string? FullPath { get; init; }

    [ObservableProperty]
    private WizardSystem? system;
}

public sealed partial class WizardOption : ObservableObject
{
    public required string Label { get; init; }
    /// <summary>null — «Пропустить».</summary>
    public Action<C4GenConfig, WizardQuestion>? Apply { get; init; }

    [ObservableProperty]
    private bool isSelected;
}

/// <summary>Спорное место (шаг 3): вопрос, варианты ответа, для внешней системы — её название.</summary>
public sealed partial class WizardQuestion : ObservableObject
{
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public List<WizardOption> Options { get; } = [];
    public bool HasName { get; init; }

    [ObservableProperty]
    private string name = "";

    public WizardOption? Selected => Options.FirstOrDefault(o => o.IsSelected);

    [RelayCommand]
    private void Pick(WizardOption option)
    {
        foreach (var o in Options) o.IsSelected = o == option;
        OnPropertyChanged(nameof(Selected));
    }
}

/// <summary>
/// Мастер нового профиля: 1) что нашлось (проверка без записи) → 2) контуры → 3) спорные места →
/// 4) конфиг сохранён, модель сгенерирована. Каждый шаг делает реальную работу; закрыть можно в любой момент.
/// </summary>
public sealed partial class WizardViewModel : ObservableObject
{
    private readonly WorkerClient worker;
    private CancellationTokenSource? cts;

    public WizardViewModel(WorkerClient worker, string? root = null)
    {
        this.worker = worker;
        if (!string.IsNullOrWhiteSpace(root)) RootPath = root;
    }

    /// <summary>Итог для главного окна: созданный профиль и результат генерации.</summary>
    public Profile? CreatedProfile { get; private set; }
    public GenerateResult? FinalResult { get; private set; }
    public event Action<bool>? CloseRequested;

    public static readonly string[] StepTitles = ["Папка и находки", "Контуры", "Догадки", "Готово"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepText), nameof(CanGoBack), nameof(NextLabel), nameof(IsStep0), nameof(IsStep1), nameof(IsStep2), nameof(IsStep3), nameof(StepItems))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand))]
    private int step;

    public sealed record StepItem(string Mark, string Title, bool IsDone, bool IsCurrent);

    public IReadOnlyList<StepItem> StepItems =>
        StepTitles.Select((t, i) => new StepItem(i < Step ? "✓" : (i + 1).ToString(), t, i < Step, i == Step)).ToList();

    public bool IsStep0 => Step == 0;
    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public string StepText => $"Шаг {Step + 1} из 4 · можно закрыть и вернуться позже";
    public bool CanGoBack => Step is 1 or 2 && !IsBusy;
    public string NextLabel => Step switch { 2 => "Сохранить и сгенерировать", 3 => "Закрыть", _ => "Далее" };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand), nameof(AnalyzeCommand))]
    private bool isBusy;

    [ObservableProperty]
    private string status = "";

    [ObservableProperty]
    private string? error;

    // ================================================================== шаг 1: папка и находки

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand))]
    private string rootPath = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnalysis))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    private GenerateResult? analysis;

    public bool HasAnalysis => Analysis is not null;

    public sealed record Stat(string Count, string Label, string Items);
    public ObservableCollection<Stat> Stats { get; } = [];

    /// <summary>В папке уже есть c4gen.json — мастер дополнит его, ничего не затирая.</summary>
    [ObservableProperty]
    private bool hasConfig;

    private string ConfigPath => Path.Combine(RootPath, "c4gen.json");

    [RelayCommand]
    private async Task BrowseAsync()
    {
        var dialog = new OpenFolderDialog { Title = "Папка профиля: репозиторий, монорепо или папка модов" };
        if (dialog.ShowDialog() != true) return;
        RootPath = dialog.FolderName;
        await AnalyzeAsync();
    }

    private bool CanAnalyze() => !IsBusy && Directory.Exists(RootPath);

    /// <summary>Проверка без записи (check): что увидит генератор.</summary>
    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private async Task AnalyzeAsync()
    {
        Analysis = null;
        Stats.Clear();
        Error = null;
        var configText = File.Exists(ConfigPath) ? File.ReadAllText(ConfigPath) : null;
        HasConfig = configText is not null;

        await RunAsync("Поиск", async ct =>
        {
            var result = await worker.GenerateAsync(new Profile { Root = RootPath }, check: true, noCache: false, Progress(), ct);
            Analysis = result;
            FillStats(result);
            Status = $"Готово. Ничего не записано — это только просмотр.";
        });
    }

    private void FillStats(GenerateResult r)
    {
        var containers = r.Elements.Where(e => e.Kind == "container").ToList();
        var gateways = containers.Where(e => e.Tags.Contains("gateway")).ToList();
        var fronts = containers.Where(e => e.Tags.Contains("frontend")).ToList();
        var services = containers.Except(gateways).Except(fronts).ToList();
        var resources = r.Elements.Where(e => e.IsRoot && e.Tags.Contains("infrastructure")).Select(e => e.Title).Distinct().ToList();
        var externals = r.Elements.Where(e => e.IsRoot && e.Kind == "external_system").ToList();
        var events = r.Relations.Where(x => x.Kind == "async")
            .SelectMany(x => x.Title.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct().Count();

        static string List(IEnumerable<string> items, int max = 4)
        {
            var all = items.ToList();
            return string.Join("\n", all.Take(max)) + (all.Count > max ? $"\n… и ещё {all.Count - max}" : "");
        }

        // экосистемы: что нашлось в папке и что участвует (.NET — лишь одна из них)
        var ecosystems = r.Ecosystems.Where(e => e.Enabled || e.Detected).ToList();
        Stats.Add(new Stat(r.Ecosystems.Count(e => e.Enabled).ToString(), "экосистем",
            List(ecosystems.Select(e => $"{(e.Enabled ? "✓" : "—")} {e.Name}: {e.Reason}"), 6)));
        if (r.Solutions.Count > 0)
            Stats.Add(new Stat(r.Solutions.Count.ToString(), "солюшенов", List(r.Solutions.Select(s => Path.GetFileName(s)))));
        Stats.Add(new Stat(services.Count.ToString(), "сервисов", List(services.Select(s => s.Title))));
        Stats.Add(new Stat(gateways.Count.ToString(), "шлюзов", List(gateways.Select(g => g.Title))));
        Stats.Add(new Stat(fronts.Count.ToString(), "фронтов", List(fronts.Select(f => f.Project ?? f.Title))));
        Stats.Add(new Stat(resources.Count.ToString(), "ресурсов", List(resources)));
        Stats.Add(new Stat(events.ToString(), "интеграционных событий", externals.Count > 0 ? $"внешних систем: {externals.Count}" : ""));
    }

    // ================================================================== шаг 2: контуры

    public ObservableCollection<WizardSystem> Systems { get; } = [];
    public ObservableCollection<WizardAssignment> Assignments { get; } = [];

    [RelayCommand]
    private void AddSystem()
    {
        var system = new WizardSystem { Title = $"Система {Systems.Count + 1}" };
        Systems.Add(system);
    }

    [RelayCommand]
    private void RemoveSystem(WizardSystem system)
    {
        if (Systems.Count <= 1) return;
        Systems.Remove(system);
        foreach (var a in Assignments.Where(a => a.System == system)) a.System = Systems[0];
    }

    private void PrepareSystems()
    {
        if (Analysis is null || Assignments.Count > 0) return;
        var existing = File.Exists(ConfigPath) ? C4GenConfig.Load(ConfigPath) : null;

        if (existing?.Systems.Count > 0)
        {
            foreach (var s in existing.Systems) Systems.Add(new WizardSystem { Id = s.Id, Title = s.Title ?? s.Id });
        }
        else if (Analysis.Solutions.Count > 1)
        {
            Systems.Add(new WizardSystem { Title = "Внутренний контур" });
            Systems.Add(new WizardSystem { Title = "Внешний контур" });
        }
        else
        {
            Systems.Add(new WizardSystem { Title = existing?.Name ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(RootPath)) });
        }

        var containers = Analysis.Elements.Where(e => e.Kind == "container").ToList();
        foreach (var solution in Analysis.Solutions)
        {
            var name = Path.GetFileName(solution);
            var stem = Path.GetFileNameWithoutExtension(solution);
            var count = containers.Count(c => !c.Tags.Contains("frontend") && c.Solutions.Contains(stem, StringComparer.OrdinalIgnoreCase));
            var bySource = existing?.Sources.FirstOrDefault(s => s.System is { Length: > 0 } && string.Equals(s.Analyzer, "dotnet", StringComparison.OrdinalIgnoreCase)
                                                                  && SystemPlacement.SolutionMatches(stem, s.Path))?.System;
            var rule = bySource is null ? null
                : existing!.Systems.FirstOrDefault(s => string.Equals(s.Id, bySource, StringComparison.OrdinalIgnoreCase));
            Assignments.Add(new WizardAssignment
            {
                Name = name,
                FullPath = solution,
                Detail = $"солюшен · сервисов: {count}",
                IsFrontend = false,
                System = Systems.FirstOrDefault(s => rule is not null && s.Id == rule.Id) ?? Systems[0],
            });
        }
        foreach (var front in containers.Where(c => c.Tags.Contains("frontend")))
        {
            var folder = front.Project ?? front.Title;
            // система фронта — из его записи в реестре или из источника node, который на него указывает
            var bySystem = existing is null ? null
                : ElementRegistry.Find(existing.Elements, folder)?.System
                  ?? existing.Sources.FirstOrDefault(s => s.System is { Length: > 0 } && string.Equals(s.Analyzer, "node", StringComparison.OrdinalIgnoreCase)
                                                         && Glob.IsMatch(folder, Path.GetFileName(s.Path.TrimEnd('/', '\\'))))?.System;
            var rule = bySystem is null ? null
                : existing!.Systems.FirstOrDefault(s => string.Equals(s.Id, bySystem, StringComparison.OrdinalIgnoreCase));
            // по умолчанию — система, где больше всего солюшенов; при двух контурах фронт стоит проверить руками
            Assignments.Add(new WizardAssignment
            {
                Name = folder,
                Detail = $"фронт · {front.Technology}",
                IsFrontend = true,
                System = Systems.FirstOrDefault(s => rule is not null && s.Id == rule.Id) ?? Systems[0],
            });
        }
    }

    // ================================================================== шаг 3: спорные места

    public ObservableCollection<WizardQuestion> Questions { get; } = [];

    [ObservableProperty]
    private string questionsNote = "";

    private const int MaxQuestions = 8;

    private void PrepareQuestions()
    {
        if (Analysis is null || Questions.Count > 0) return;
        var issues = Analysis.Issues;
        var elements = Analysis.Elements.GroupBy(e => e.Fqn).ToDictionary(g => g.Key, g => g.First());
        string TitleOf(string fqn) => elements.TryGetValue(fqn, out var e) ? e.Title : fqn;
        string? ProjectOf(string fqn) => elements.TryGetValue(fqn, out var e) ? e.Project : null;
        var all = new List<(int Weight, WizardQuestion Question)>();

        // внешние системы по имени клиента — чаще всего нуждаются в нормальном названии
        foreach (var group in issues.Inferred.Where(m => m.Auto).GroupBy(m => m.Target))
        {
            var id = group.Key.Contains('.') ? group.Key[(group.Key.LastIndexOf('.') + 1)..] : group.Key;
            var clients = group.Select(m => m.Client).Distinct().ToList();
            var hosts = group.Select(m => m.Host).OfType<string>().Distinct().ToList();
            var callers = group.Select(m => m.Container).Distinct().ToList();
            var q = new WizardQuestion
            {
                Title = $"{string.Join(", ", callers.Take(3))} → «{clients[0]}» — это внешняя система?",
                Detail = hosts.Count > 0 ? $"Адрес: {string.Join(", ", hosts)}" : "Адреса в конфигах нет — найдено по имени клиента в коде",
                HasName = true,
                Name = TitleOf(group.Key),
            };
            q.Options.Add(new WizardOption { Label = "Да", Apply = (c, x) => ConfigEdits.AddExternal(c, id, x.Name, clients, hosts) });
            q.Options.Add(new WizardOption { Label = "Не рисовать", Apply = (c, _) => clients.ForEach(cl => ConfigEdits.Exclude(c, cl)) });
            q.Options.Add(new WizardOption { Label = "Пропустить" });
            all.Add((100 + callers.Count, q));
        }

        // неоднозначные адресаты — без ответа связь не рисуется
        foreach (var a in issues.Ambiguous)
        {
            var q = new WizardQuestion
            {
                Title = $"{a.Container}: «{a.Reference}» подходит нескольким сервисам",
                Detail = "Связь не будет нарисована, пока не выберете",
            };
            foreach (var candidate in a.Candidates.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var project = ProjectOf(candidate);
                if (project is null) continue;
                q.Options.Add(new WizardOption { Label = TitleOf(candidate), Apply = (c, _) => ConfigEdits.AddHost(c, project, a.Reference) });
            }
            q.Options.Add(new WizardOption { Label = "Пропустить" });
            if (q.Options.Count > 1) all.Add((90, q));
        }

        // события, которые создаются только в общих библиотеках
        foreach (var group in issues.SharedPublishers.GroupBy(p => p.Message))
        {
            var first = group.First();
            var q = new WizardQuestion
            {
                Title = $"Кто публикует {first.Message}?",
                Detail = $"Событие создаётся только в общей библиотеке {first.Library} — генератор не знает, какой сервис его отправляет",
            };
            foreach (var candidate in group.SelectMany(p => p.Candidates.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).Distinct())
                q.Options.Add(new WizardOption { Label = candidate, Apply = (c, _) => ConfigEdits.SetPublisher(c, first.Message, candidate) });
            q.Options.Add(new WizardOption { Label = "Пропустить" });
            all.Add((80, q));
        }

        // догадки по похожему имени
        foreach (var m in issues.Inferred.Where(m => !m.Auto))
        {
            var project = ProjectOf(m.Target);
            var hint = m.Host ?? m.Client;
            var q = new WizardQuestion
            {
                Title = $"{m.Container} → {TitleOf(m.Target)}?",
                Detail = $"Найдено по похожему имени «{m.Client}»{(m.Host is null ? "" : $", хост {m.Host}")}",
            };
            if (project is not null) q.Options.Add(new WizardOption { Label = "Да", Apply = (c, _) => ConfigEdits.AddHost(c, project, hint) });
            q.Options.Add(new WizardOption { Label = "Нет, не рисовать", Apply = (c, _) => ConfigEdits.Exclude(c, m.Client) });
            q.Options.Add(new WizardOption { Label = "Пропустить" });
            all.Add((50, q));
        }

        foreach (var (_, q) in all.OrderByDescending(x => x.Weight).Take(MaxQuestions)) Questions.Add(q);
        var rest = all.Count - Questions.Count;
        QuestionsNote = all.Count == 0
            ? "Спорных мест нет — генератор во всём уверен."
            : rest > 0 ? $"Показаны {Questions.Count} из {all.Count} самых важных. Остальные — во вкладке «Проблемы» после генерации."
            : "Неотвеченные можно решить позже во вкладке «Проблемы».";
    }

    // ================================================================== шаг 4: сохранить и сгенерировать

    [ObservableProperty]
    private string summary = "";

    [ObservableProperty]
    private int remainingIssues;

    /// <summary>Куда перейти в главном окне после закрытия: "preview", "problems" или null.</summary>
    public string? AfterClose { get; private set; }

    public event Action? CiCopied;

    [RelayCommand]
    private void OpenPreview()
    {
        AfterClose = "preview";
        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void OpenProblems()
    {
        AfterClose = "problems";
        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void CopyCi()
    {
        Clipboard.SetText(CiSnippet);
        CiCopied?.Invoke();
        Status = "Скопировано в буфер обмена";
    }

    public string CiSnippet => "dotnet tool install -g Tools.C4Gen\nc4gen check            # код 3 — модель устарела";

    /// <summary>
    /// Перед записью c4gen.json (путь): окно спрашивает про несохранённое, если этот конфиг открыт в «Настройках» (0.7.17).
    /// false — не записывать.
    /// </summary>
    public Func<string, bool>? BeforeWrite { get; set; }

    private async Task FinishAsync()
    {
        if (BeforeWrite?.Invoke(ConfigPath) == false)
        {
            Status = "Не записано: в «Настройках» этого профиля есть несохранённое — сохраните или откажитесь от него.";
            return;
        }
        // конфиг: существующий + контуры + ответы (ничего заданного не затирается); сохранённое из «Настроек» — уже на диске
        var config = File.Exists(ConfigPath) ? C4GenConfig.Load(ConfigPath) : C4GenConfig.Default(RootPath);
        config.Schema ??= "./c4gen.schema.json";

        var used = Systems.Where(s => Assignments.Any(a => a.System == s)).ToList();
        if (used.Count > 1)
        {
            // системы — только id и заголовок; что в них входит — system у источников .NET и у записей фронтов в реестре
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var idOf = used.ToDictionary(s => s, s => Ids.Unique(s.Id ?? Ids.ToId(s.Title), ids));
            config.Systems = used.Select(s => new SystemConfig
            {
                Id = idOf[s],
                Title = s.Title,
            }).ToList();
            foreach (var a in Assignments.Where(a => a.IsFrontend && a.System is not null && idOf.ContainsKey(a.System)))
                ElementRegistry.FindOrAdd(config.Elements, a.Name, ElementEntry.Frontend).System = idOf[a.System!];
            var configDir = Path.GetDirectoryName(Path.GetFullPath(ConfigPath)) ?? RootPath;
            foreach (var a in Assignments.Where(a => !a.IsFrontend && a.FullPath is not null && a.System is not null && idOf.ContainsKey(a.System)))
            {
                var path = Path.GetRelativePath(configDir, a.FullPath!).Replace('\\', '/');
                var source = config.Sources.FirstOrDefault(s => string.Equals(s.Analyzer, "dotnet", StringComparison.OrdinalIgnoreCase)
                                                                && string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase));
                if (source is null) config.Sources.Add(source = new SourceConfig { Analyzer = "dotnet", Kind = "solution", Path = path });
                source.System = idOf[a.System!];
            }
        }
        else if (used.Count == 1)
        {
            config.Systems = [];
            config.Name = used[0].Title;
        }

        var answered = 0;
        foreach (var q in Questions)
        {
            if (q.Selected?.Apply is not { } apply) continue;
            apply(config, q);
            answered++;
        }
        config.Normalize(RootPath);

        Directory.CreateDirectory(RootPath);
        // один писатель (0.7.9): поверх существующего c4gen.json — точечно, комментарии остаются; не вышло — целиком
        // (пользователь уже подтвердил перезапись в BeforeWrite)
        ConfigFile.Write(ConfigPath, config, wholeOnFailure: true);
        var schema = Path.Combine(RootPath, "c4gen.schema.json");
        if (!File.Exists(schema)) File.WriteAllText(schema, ConfigSchema.Generate(), new UTF8Encoding(false));

        CreatedProfile = new Profile { Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(RootPath)), Root = RootPath };
        await RunAsync("Генерация", async ct =>
        {
            var result = await worker.GenerateAsync(CreatedProfile, check: false, noCache: false, Progress(), ct);
            FinalResult = result;
            var containers = result.Elements.Count(e => e.Kind == "container");
            RemainingIssues = result.Issues.Inferred.Count + result.Issues.Ambiguous.Count + result.Issues.UnresolvedHttp.Count;
            Summary =
                $"Конфиг сохранён: {ConfigPath}\n" +
                $"   систем: {Math.Max(used.Count, 1)}, ответов на вопросы: {answered}\n" +
                $"Модель сгенерирована: {result.OutputDir}\n" +
                $"   контейнеров: {containers}, связей: {result.Relations.Count}, по догадке: {result.Relations.Count(r => r.Inferred)}";
            Step = 3;
        });
    }

    // ================================================================== навигация

    private bool CanNext() => !IsBusy && (Step != 0 || HasAnalysis);

    [RelayCommand(CanExecute = nameof(CanNext))]
    private async Task NextAsync()
    {
        switch (Step)
        {
            case 0:
                PrepareSystems();
                Step = 1;
                break;
            case 1:
                PrepareQuestions();
                Step = 2;
                break;
            case 2:
                await FinishAsync();
                break;
            default:
                CloseRequested?.Invoke(true);
                break;
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Back() => Step--;

    [RelayCommand]
    private void Cancel()
    {
        cts?.Cancel();
        CloseRequested?.Invoke(FinalResult is not null);
    }

    private async Task RunAsync(string title, Func<CancellationToken, Task> action)
    {
        cts = new CancellationTokenSource();
        IsBusy = true;
        Error = null;
        Status = title + "…";
        try
        {
            await action(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Status = "Отменено";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Status = "";
        }
        finally
        {
            IsBusy = false;
            cts.Dispose();
            cts = null;
        }
    }

    private Progress<WorkerProgress> Progress() => new(p => Status = $"{p.Stage}: {p.Message}");
}
