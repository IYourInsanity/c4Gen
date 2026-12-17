using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

public sealed record QualityCategory(string Name, int Count)
{
    public string Label => $"{Name} {Count}";
}

/// <summary>Сервис и его находки — «здоровье» для списка слева (и потом для тепловой карты на схеме).</summary>
public sealed record ServiceHealth(string Title, string? Fqn, int Errors, int Warnings, int Infos)
{
    public int Total => Errors + Warnings + Infos;
    /// <summary>Ширина полоски 0..1 относительно худшего сервиса (задаётся при построении).</summary>
    public double Share { get; init; }
    public double BarWidth => 6 + Share * 120;
}

public sealed record QualityTile(string Value, string Label, string Tone);

/// <summary>
/// Вкладка «Качество». Архитектурные правила приходят с каждой генерацией (быстро);
/// пакеты — по кнопке «Полная проверка» и сохраняются до следующей полной проверки,
/// чтобы обычная генерация их не стирала.
/// </summary>
public sealed partial class QualityViewModel : ObservableObject
{
    /// <summary>
    /// Подвкладка «Настройки»: ключи quality из c4gen.json — форма редактора «Настроек» (один писатель), в «Настройках» их больше нет (0.7.19).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabIndex))]
    private bool showSettings;

    /// <summary>Чипы подвкладок: 0 — основное, 1 — «Настройки».</summary>
    public int TabIndex
    {
        get => ShowSettings ? 1 : 0;
        set => ShowSettings = value == 1;
    }

    public delegate Task RunDelegate(string title, Func<IProgress<WorkerProgress>, CancellationToken, Task> action);

    private readonly WorkerClient worker;
    private readonly Func<Profile?> profile;
    private readonly Func<GenerateResult?> result;
    private readonly ConfigEditorViewModel editor;
    private readonly Action<string> notify;
    private readonly Action<string, int> openFile;
    private readonly RunDelegate run;

    private List<FindingDto> packageFindings = [];
    private List<string> packageNotes = [];
    private string? packageOutputDir;
    private DateTimeOffset? packagesCheckedAt;

    public QualityViewModel(WorkerClient worker, Func<Profile?> profile, Func<GenerateResult?> result, ConfigEditorViewModel editor,
        Action<string> notify, Action<string, int> openFile, RunDelegate run)
    {
        this.worker = worker;
        this.profile = profile;
        this.result = result;
        this.editor = editor;
        this.notify = notify;
        this.openFile = openFile;
        this.run = run;
        FindingsView = CollectionViewSource.GetDefaultView(Findings);
        FindingsView.Filter = Filter;
    }

    public ObservableCollection<FindingDto> Findings { get; } = [];
    public ICollectionView FindingsView { get; }
    public ObservableCollection<QualityCategory> Categories { get; } = [];
    /// <summary>Экосистемы (анализаторы) с находками; фильтр виден, когда их больше одной.</summary>
    public ObservableCollection<QualityCategory> Ecosystems { get; } = [];
    public bool HasEcosystems => Ecosystems.Count > 2;
    public ObservableCollection<ServiceHealth> Services { get; } = [];
    public ObservableCollection<QualityTile> Tiles { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];

    [ObservableProperty]
    private QualityReply? report;

    [ObservableProperty]
    private QualityCategory? selectedCategory;

    [ObservableProperty]
    private ServiceHealth? selectedService;

    [ObservableProperty]
    private QualityCategory? selectedEcosystem;

    [ObservableProperty]
    private FindingDto? selectedFinding;

    [ObservableProperty]
    private bool onlyNew;

    [ObservableProperty]
    private string search = "";

    [ObservableProperty]
    private string packagesState = "Пакеты не проверялись — «Полная проверка»";

    [ObservableProperty]
    private string codeState = "Код не проверялся — «Проверить код»";

    public bool HasFindings => Findings.Count > 0;
    public bool HasNotes => Notes.Count > 0;
    public string BaselineState => Report is null ? ""
        : Report.HasBaseline ? $"База: новых {Findings.Count(f => f.IsNew)}, исправлено {Report.Fixed}"
        : "Базовой линии нет — все находки считаются новыми";

    partial void OnSelectedCategoryChanged(QualityCategory? value) => FindingsView.Refresh();
    partial void OnSelectedServiceChanged(ServiceHealth? value) => FindingsView.Refresh();
    partial void OnSelectedEcosystemChanged(QualityCategory? value) => FindingsView.Refresh();
    partial void OnOnlyNewChanged(bool value) => FindingsView.Refresh();
    partial void OnSearchChanged(string value) => FindingsView.Refresh();

    private bool Filter(object o) =>
        o is FindingDto f
        && (SelectedCategory is null || SelectedCategory.Name == "Все" || f.Category == SelectedCategory.Name)
        && (SelectedEcosystem is null || SelectedEcosystem.Name == "Все" || f.Analyzer == SelectedEcosystem.Name)
        && (SelectedService is null || SelectedService.Fqn is null || f.Element == SelectedService.Fqn)
        && (!OnlyNew || f.IsNew)
        && (string.IsNullOrWhiteSpace(Search)
            || Search.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .All(w => $"{f.RuleId} {f.Title} {f.Message} {f.Subject} {f.File}".Contains(w, StringComparison.OrdinalIgnoreCase)));

    public void Clear()
    {
        Report = null;
        Findings.Clear();
        Categories.Clear();
        Ecosystems.Clear();
        Services.Clear();
        Tiles.Clear();
        Notes.Clear();
        SelectedFinding = null;
        Refresh();
    }

    /// <summary>Отчёт генерации (без пакетов) — дополняется пакетами последней полной проверки той же модели.</summary>
    public void Show(QualityReply? reply)
    {
        if (reply is null)
        {
            Clear();
            return;
        }
        if (reply.PackagesAudited)
        {
            packageFindings = reply.Findings.Where(f => f.IsPackage).ToList();
            packageNotes = reply.Notes.ToList();
            packageOutputDir = reply.OutputDir;
            packagesCheckedAt = reply.CreatedAt;
        }
        else if (packageOutputDir is not null && string.Equals(packageOutputDir, reply.OutputDir, StringComparison.OrdinalIgnoreCase))
        {
            // повторный Show того же отчёта (после «Принять») не должен дублировать пакеты
            reply.Findings.RemoveAll(f => f.IsPackage);
            reply.Findings.AddRange(packageFindings);
            foreach (var note in packageNotes.Where(n => !reply.Notes.Contains(n))) reply.Notes.Add(note);
        }
        else
        {
            packageFindings = [];
            packageNotes = [];
            packageOutputDir = null;
            packagesCheckedAt = null;
        }

        var previous = SelectedFinding?.Fingerprint;
        Report = reply;
        Findings.Clear();
        foreach (var f in reply.Findings.OrderByDescending(f => f.IsNew).ThenByDescending(f => f.Rank).ThenBy(f => f.RuleId).ThenBy(f => f.Subject))
            Findings.Add(f);
        Notes.Clear();
        foreach (var note in reply.Notes.Distinct()) Notes.Add(note);

        var selectedCategory = SelectedCategory?.Name;
        Categories.Clear();
        Categories.Add(new QualityCategory("Все", Findings.Count));
        foreach (var group in Findings.GroupBy(f => f.Category)) Categories.Add(new QualityCategory(group.Key, group.Count()));
        SelectedCategory = Categories.FirstOrDefault(c => c.Name == selectedCategory) ?? Categories[0];

        var selectedEcosystem = SelectedEcosystem?.Name;
        Ecosystems.Clear();
        Ecosystems.Add(new QualityCategory("Все", Findings.Count));
        foreach (var group in Findings.GroupBy(f => f.Analyzer).OrderBy(g => g.Key == "dotnet" ? "" : g.Key, StringComparer.Ordinal))
            Ecosystems.Add(new QualityCategory(group.Key, group.Count()));
        SelectedEcosystem = Ecosystems.FirstOrDefault(c => c.Name == selectedEcosystem) ?? Ecosystems[0];
        OnPropertyChanged(nameof(HasEcosystems));

        BuildServices();
        Tiles.Clear();
        Tiles.Add(new QualityTile(Findings.Count(f => f.Severity == "Error").ToString(), "ошибок", "error"));
        Tiles.Add(new QualityTile(Findings.Count(f => f.Severity == "Warning").ToString(), "предупреждений", "warning"));
        Tiles.Add(new QualityTile(Findings.Count(f => f.Severity == "Info").ToString(), "заметок", "info"));
        if (reply.HasBaseline)
        {
            Tiles.Add(new QualityTile(Findings.Count(f => f.IsNew).ToString(), "новых с базы", "new"));
            Tiles.Add(new QualityTile(reply.Fixed.ToString(), "исправлено", "fixed"));
        }

        PackagesState = packagesCheckedAt is { } at
            ? $"Пакеты проверены {at.LocalDateTime:dd.MM HH:mm}"
            : "Пакеты не проверялись — «Полная проверка»";
        CodeState = reply.CodeAnalysis is { } code
            ? $"Код проверен {code.FinishedAt.LocalDateTime:dd.MM HH:mm} ({string.Join(", ", code.Analyzers)})" +
              (code.Targets.Count(t => !t.Succeeded) is > 0 and var failed ? $", не собралось: {failed}" : "")
            : "Код не проверялся — «Проверить код»";
        SelectedFinding = Findings.FirstOrDefault(f => f.Fingerprint == previous) ?? FindingsView.Cast<FindingDto>().FirstOrDefault();
        Refresh();
    }

    private void BuildServices()
    {
        var titles = result()?.Elements.ToDictionary(e => e.Fqn, e => e.Title, StringComparer.Ordinal) ?? [];
        var selected = SelectedService?.Fqn;
        var rows = Findings
            .GroupBy(f => f.Element)
            .Select(g => new ServiceHealth(
                g.Key is null ? "Без сервиса" : titles.GetValueOrDefault(g.Key, g.Key),
                g.Key,
                g.Count(f => f.Severity == "Error"),
                g.Count(f => f.Severity == "Warning"),
                g.Count(f => f.Severity == "Info")))
            .OrderByDescending(s => s.Errors * 100 + s.Warnings * 10 + s.Infos)
            .ThenBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var worst = Math.Max(1, rows.Select(r => r.Errors * 4 + r.Warnings * 2 + r.Infos).DefaultIfEmpty(0).Max());
        Services.Clear();
        Services.Add(new ServiceHealth("Все сервисы", null, 0, 0, 0));
        foreach (var row in rows) Services.Add(row with { Share = (row.Errors * 4.0 + row.Warnings * 2 + row.Infos) / worst });
        SelectedService = Services.FirstOrDefault(s => s.Fqn == selected && selected is not null) ?? Services[0];
    }

    private void Refresh()
    {
        FindingsView.Refresh();
        OnPropertyChanged(nameof(HasFindings));
        OnPropertyChanged(nameof(HasNotes));
        OnPropertyChanged(nameof(BaselineState));
    }

    // ================================================================== действия

    /// <summary>Правила + пакеты (dotnet list package --vulnerable, npm audit).</summary>
    [RelayCommand]
    private Task RunFullAsync()
    {
        if (profile() is not { } p) return Task.CompletedTask;
        return run("Анализ качества", async (progress, ct) => Show(await worker.AnalyzeAsync(p, packages: true, progress, ct)));
    }

    /// <summary>
    /// Проверка кода сторонними анализаторами (по умолчанию Sonar): dotnet build солюшенов с анализаторами — минуты.
    /// Отчёты остаются в &lt;модель&gt;/.c4gen/roslyn, и их находки дальше видны при каждой генерации.
    /// </summary>
    [RelayCommand]
    private Task RunCodeAsync()
    {
        if (profile() is not { } p) return Task.CompletedTask;
        return run("Проверка кода", async (progress, ct) => Show(await worker.AnalyzeAsync(p, packages: false, progress, ct, code: true)));
    }

    /// <summary>Только правила, без пакетов — быстро (то же, что после генерации).</summary>
    [RelayCommand]
    private Task RunRulesAsync()
    {
        if (profile() is not { } p) return Task.CompletedTask;
        return run("Правила качества", async (progress, ct) => Show(await worker.AnalyzeAsync(p, packages: false, progress, ct)));
    }

    /// <summary>Все текущие находки — известные: дальше «новыми» будут только появившиеся после этого.</summary>
    [RelayCommand]
    private async Task AcceptAsync()
    {
        if (profile() is not { } p || Report is null) return;
        if (MessageBox.Show($"Принять {Findings.Count} находок как известные?\nДальше «новыми» (и красными в CI) будут только те, что появятся после этого.\n" +
                            "Файл базы — <модель>/.c4gen/quality-baseline.json, его стоит закоммитить.",
                "c4gen", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            var count = await worker.AcceptQualityAsync(p, Findings, Report.PackagesAudited || packagesCheckedAt is not null, Report.UnavailableSources);
            foreach (var f in Findings) f.IsNew = false;
            foreach (var f in packageFindings) f.IsNew = false;
            Report.HasBaseline = true;
            Report.Fixed = 0;
            Show(Report);
            notify($"Базовая линия: {count} находок");
        }
        catch (Exception ex)
        {
            notify(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ClearBaselineAsync()
    {
        if (profile() is not { } p || Report is null) return;
        if (MessageBox.Show("Сбросить базовую линию? Все находки снова станут новыми.", "c4gen", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await worker.AcceptQualityAsync(p, null, false);
        foreach (var f in Findings) f.IsNew = true;
        Report.HasBaseline = false;
        Show(Report);
    }

    [RelayCommand]
    private void OpenFinding(FindingDto? finding)
    {
        finding ??= SelectedFinding;
        if (finding?.File is null) return;
        openFile(finding.File, finding.Line);
    }

    /// <summary>Доказательство вида «путь:строка» или «… — путь:строка» → открыть файл.</summary>
    [RelayCommand]
    private void OpenEvidence(string? evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence)) return;
        var url = evidence.IndexOf("http", StringComparison.Ordinal);
        if (url >= 0)
        {
            Shell.OpenUrl(evidence[url..].Trim());
            return;
        }
        var match = System.Text.RegularExpressions.Regex.Match(evidence, @"(?<file>(?:[A-Za-z]:[\\/])?[\w./\\-]+\.\w+)(?::(?<line>\d+))?");
        if (!match.Success) return;
        openFile(match.Groups["file"].Value, int.TryParse(match.Groups["line"].Value, out var line) ? line : 1);
    }

    [RelayCommand]
    private void OpenHelp(FindingDto? finding)
    {
        finding ??= SelectedFinding;
        if (finding?.HelpUrl is { } url) Shell.OpenUrl(url);
    }

    /// <summary>quality.rules[ID] = off — правило не нужно этому проекту.</summary>
    [RelayCommand]
    private void DisableRule(FindingDto? finding)
    {
        finding ??= SelectedFinding;
        if (finding is null) return;
        editor.Apply(c => c.Quality.Rules[finding.RuleId] = "off", "Качество");
        notify($"{finding.RuleId} отключено в конфиге — сохраните (Ctrl+S) и перезапустите");
    }

    /// <summary>quality.ignore += «ID:объект» — исключение для одного сервиса/пакета.</summary>
    [RelayCommand]
    private void Ignore(FindingDto? finding)
    {
        finding ??= SelectedFinding;
        if (finding is null) return;
        var entry = $"{finding.RuleId}:{finding.Subject}";
        editor.Apply(c => ConfigEdits.AddUnique(c.Quality.Ignore, entry), "Качество");
        notify($"«{entry}» добавлено в quality.ignore — сохраните и перезапустите");
    }

    [RelayCommand]
    private void CopyMarkdown()
    {
        if (string.IsNullOrEmpty(Report?.Markdown)) return;
        Clipboard.SetText(Report.Markdown);
        notify("Отчёт в Markdown скопирован — для ADR, задачи или описания MR");
    }

    [RelayCommand]
    private void SaveReport()
    {
        if (Report is null) return;
        var dialog = new SaveFileDialog
        {
            FileName = "c4gen-quality.md",
            Filter = "Markdown (*.md)|*.md|SARIF (*.sarif)|*.sarif",
            InitialDirectory = Directory.Exists(Report.OutputDir) ? Report.OutputDir : null,
        };
        if (dialog.ShowDialog() != true) return;
        var sarif = dialog.FileName.EndsWith(".sarif", StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(dialog.FileName, sarif ? Report.Sarif : Report.Markdown, new UTF8Encoding(false));
        notify($"Сохранено: {dialog.FileName}");
    }
}
