using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Анализатор экосистемы: что установлено, что участвует, доверие, настройки и итог последнего запуска.</summary>
public sealed partial class AnalyzerRow : ObservableObject
{
    /// <summary>Ключи анализатора в c4gen.json изменены и не сохранены (0.7.17) — точка в списке.</summary>
    [ObservableProperty]
    private bool hasChanges;

    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Version { get; set; }
    /// <summary>Откуда берётся: встроенный, процесс по манифесту, готовый фрагмент.</summary>
    public required string Source { get; init; }
    /// <summary>Участвует (почему) | выключен | не найден в папке | нет манифеста.</summary>
    public required string State { get; set; }
    /// <summary>on | off | idle | error — цвет точки.</summary>
    public required string Tone { get; set; }
    public AnalyzerManifest? Manifest { get; init; }
    public string? ManifestPath { get; init; }
    public string? FragmentPath { get; set; }
    /// <summary>Что разбирает анализатор — из его манифеста.</summary>
    public string? Description { get; set; }
    public string LastRun { get; set; } = "не запускался";
    public int Units { get; set; }
    public int Elements { get; set; }
    public int Relations { get; set; }
    public int Contracts { get; set; }
    public int Findings { get; set; }
    public List<string> Details { get; set; } = [];
    /// <summary>поставка | доверен | не доверен | "" (готовый фрагмент, встроенный).</summary>
    public string Trust { get; set; } = "";
    public bool CanTrust => Trust == "не доверен";
    public bool IsTrusted => Trust == "доверен";
    public bool HasDetails => Details.Count > 0;
    /// <summary>Счётчики есть: из фрагмента или из журнала запуска (.NET в обычном режиме).</summary>
    public bool HasCounts { get; set; }
    public string Counts => FragmentPath is null && !HasCounts ? "—" : $"{Units} ед. · {Elements} эл. · {Relations} св. · {Contracts} контр. · {Findings} нах.";
    /// <summary>Участвует в профиле (analyzers.&lt;id&gt;.enabled или найден в папке) — переключатель в строке списка.</summary>
    public bool Enabled { get; set; }
    public bool CanToggle => Id != "?";
    /// <summary>Вторая строка в списке: итог последнего запуска или почему не участвует.</summary>
    public string Line => Tone == "on" && (FragmentPath is not null || HasCounts) ? $"{Id} · {Elements} эл. · {Relations} св. · {LastRun}" : $"{Id} · {State}";
    public string DiagnosticsTitle => $"Диагностика · {Details.Count}";

    // ---------------------------------------------------------------- форма настроек (0.7.24)

    /// <summary>Группы и поля из схемы манифеста (Core); пусто — у анализатора нет схемы настроек.</summary>
    public IReadOnlyList<SettingGroup> Schema { get; set; } = [];
    /// <summary>analyzers.&lt;id&gt;.settings на момент чтения (копия).</summary>
    public JsonObject? Current { get; set; }
    /// <summary>Схема объявлена, но не найдена или не читается.</summary>
    public string? SettingsProblem { get; set; }
    public List<SettingGroupViewModel> Groups { get; private set; } = [];
    public bool HasSettings => Groups.Count > 0;
    /// <summary>Ключи settings вне схемы: форма их не показывает и не меняет.</summary>
    public string? UnknownKeys { get; private set; }

    [ObservableProperty]
    private SettingGroupViewModel? selectedGroup;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsTitle))]
    private int unsavedCount;

    public string SettingsTitle => UnsavedCount > 0 ? $"Настройки · {UnsavedCount} изм." : "Настройки";

    /// <summary>Поля формы по схеме; <paramref name="apply"/> пишет один ключ (путь внутри settings).</summary>
    /// <param name="elsewhere">Поле правится в другом разделе окна (Sonar — в «Качестве»): в форме его нет, группа без своих
    /// полей становится переходом с пояснением <paramref name="note"/>.</param>
    public void BuildForm(Func<string, JsonNode?, string?> apply, string? note, Func<SettingField, bool> elsewhere, string? group)
    {
        Groups = Schema.Select(g =>
        {
            var fields = g.Fields.Where(f => !elsewhere(f)).Select(f => new SettingFieldViewModel(f, AnalyzerSettingsForm.Value(Current, f), apply)).ToList();
            return fields.Count == 0 && g.Fields.Count > 0
                ? new SettingGroupViewModel(g.Title, fields, note, isLink: true)
                : new SettingGroupViewModel(g.Title, fields, null);
        }).ToList();
        var unknown = AnalyzerSettingsForm.Unknown(Current, Schema);
        UnknownKeys = unknown.Count == 0 ? null
            : $"В settings есть ключи вне схемы анализатора: {string.Join(", ", unknown)}. Форма их не показывает и сохраняет как есть.";
        SelectedGroup = Groups.FirstOrDefault(g => g.Title == group) ?? Groups.FirstOrDefault();
    }

    /// <summary>Точки несохранённого и значения после «Вернуть» или правки снаружи.</summary>
    public void Sync(JsonObject? settings, Func<string, bool> unsaved)
    {
        foreach (var group in Groups)
        {
            foreach (var field in group.Fields) field.Sync(settings);
            group.ShowUnsaved(unsaved);
        }
        UnsavedCount = Groups.Sum(g => g.Fields.Count(f => f.IsUnsaved));
    }
}

/// <summary>
/// Вкладка «Анализаторы». Установленные — манифесты c4gen-analyzer.json рядом с worker (analyzers/*) и в %AppData%\c4gen\analyzers;
/// кто участвует — тем же правилом, что генерация (<see cref="AnalyzerDiscovery"/>); итог запуска — фрагменты в
/// &lt;модель&gt;/.c4gen/fragments. Здесь же — доверие к анализаторам не из поставки и форма их настроек.
/// </summary>
public sealed partial class AnalyzersViewModel : ObservableObject
{
    private readonly Func<Profile?> profile;
    private readonly Func<GenerateResult?> result;
    private readonly Func<string?> workerPath;
    private readonly Action<string> notify;
    /// <summary>Правка конфига через редактор «Настроек» — единственного писателя c4gen.json.</summary>
    private readonly Func<Action<C4GenConfig>, ConfigEditResult> editConfig;
    /// <summary>Конфиг редактора для пути профиля (null — читать с диска).</summary>
    private readonly Func<string, C4GenConfig?> editorConfig;

    public AnalyzersViewModel(Func<Profile?> profile, Func<GenerateResult?> result, Func<string?> workerPath, Action<string> notify,
        Func<Action<C4GenConfig>, ConfigEditResult> editConfig, Func<string, C4GenConfig?> editorConfig)
    {
        this.profile = profile;
        this.result = result;
        this.workerPath = workerPath;
        this.notify = notify;
        this.editConfig = editConfig;
        this.editorConfig = editorConfig;
    }

    public ObservableCollection<AnalyzerRow> Analyzers { get; } = [];

    /// <summary>Есть ли несохранённое у анализатора (id) — точка строки; задаёт окно по полосе состояния (0.7.17).</summary>
    public Func<string, bool>? HasChanges { get; set; }

    /// <summary>Перечитать точки строк после пересчёта несохранённого.</summary>
    public void ShowChanges()
    {
        var paths = UnsavedPaths?.Invoke().ToList() ?? [];
        var config = profile()?.EffectiveConfigPath is { } path ? editorConfig(path) : null;
        foreach (var row in Analyzers)
        {
            row.HasChanges = HasChanges?.Invoke(row.Id) == true;
            if (config is not null) row.Current = config.Analyzers.GetValueOrDefault(row.Id)?.Settings?.DeepClone() as JsonObject;
            row.Sync(row.Current, key => paths.Any(p => IsUnder(p, row.Id, key)));
        }
        if (codeAnalysis is not null && config is not null)
        {
            var id = FragmentBridge.AnalyzerId;
            var settings = config.Analyzers.GetValueOrDefault(id)?.Settings;
            foreach (var field in codeAnalysis.Fields) field.Sync(settings);
            codeAnalysis.ShowUnsaved(key => paths.Any(p => IsUnder(p, id, key)));
        }
    }

    [ObservableProperty]
    private AnalyzerRow? selectedAnalyzer;

    [ObservableProperty]
    private bool isLoading;

    [ObservableProperty]
    private string summary = "";

    /// <summary>analyzers рядом с worker — это поставка: им доверие не нужно.</summary>
    private string BundledRoot()
    {
        var worker = workerPath();
        return !string.IsNullOrWhiteSpace(worker) && Path.GetDirectoryName(worker) is { } dir
            ? Path.Combine(dir, "analyzers")
            : Path.Combine(AppContext.BaseDirectory, "worker", "analyzers");
    }

    /// <summary>Папки с установленными анализаторами (по порядку поиска оркестратора).</summary>
    private IEnumerable<string> ManifestRoots()
    {
        yield return BundledRoot();
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "c4gen", "analyzers");
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var p = profile();
        var outDir = result()?.OutputDir ?? p?.OutputDir ?? (p is null ? null : Path.Combine(p.RootDirectory, "docs", "c4"));
        var configPath = p?.EffectiveConfigPath;
        var rootDir = p?.RootDirectory;
        // конфиг редактора (в том числе несохранённый) — снимком: Load идёт в фоне
        var snapshot = configPath is null ? null : editorConfig(configPath)?.SerializeMinimal();
        var selected = SelectedAnalyzer?.Id;
        var group = SelectedAnalyzer?.SelectedGroup?.Title;
        var bundled = BundledRoot();
        IsLoading = true;
        try
        {
            var rows = await Task.Run(() => Load(ManifestRoots().ToList(), bundled, configPath, snapshot, outDir, rootDir));
            Analyzers.Clear();
            foreach (var row in rows)
            {
                var current = row;
                row.BuildForm((path, value) => ApplySetting(current.Id, path, value), CodeAnalysisNote, f => IsCodeAnalysis(current.Id, f),
                    row.Id == selected ? group : null);
                Analyzers.Add(row);
            }
            ShowChanges();
            SelectedAnalyzer = Analyzers.FirstOrDefault(a => a.Id == selected) ?? Analyzers.FirstOrDefault();
            var on = rows.Count(r => r.Tone == "on");
            Summary = $"участвует {on} из {rows.Count}" + (outDir is null ? "" : $" · фрагменты: {Path.Combine(outDir, ".c4gen", "fragments")}");
        }
        catch (Exception ex)
        {
            notify("Анализаторы: " + ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal IEnumerable<AnalyzerManifest> CatalogManifests(C4GenConfig config, string dir)
    {
        var installed = Installed(ManifestRoots(), []);
        foreach (var (id, settings) in config.Analyzers)
            if (settings?.Manifest is { Length: > 0 } custom)
            {
                var path = Path.GetFullPath(custom, dir);
                if (File.Exists(path) && TryManifest(path) is { } manifest) installed[id] = (manifest, path);
            }
        return installed.Values.Select(x => x.Manifest);
    }

    private static Dictionary<string, (AnalyzerManifest Manifest, string Path)> Installed(IEnumerable<string> roots, List<string> broken)
    {
        // установленные
        var manifests = new Dictionary<string, (AnalyzerManifest Manifest, string Path)>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots.Where(Directory.Exists))
        foreach (var file in Directory.EnumerateFiles(root, AnalyzerManifest.FileName, SearchOption.AllDirectories))
        {
            try
            {
                var manifest = ProtocolJson.ReadManifestFile(file);
                manifests.TryAdd(manifest.Id, (manifest, file));
            }
            catch (ProtocolException ex)
            {
                broken.Add($"{file}: {ex.Message}");
            }
        }

        return manifests;
    }

    private static List<AnalyzerRow> Load(List<string> roots, string bundledRoot, string? configPath, string? configSnapshot, string? outDir, string? rootDir)
    {
        var broken = new List<string>();
        var manifests = Installed(roots, broken);

        // конфиг и кто участвует — тем же правилом, что генерация
        var configDir = configPath is null ? null : Path.GetDirectoryName(configPath);
        var config = configSnapshot is not null ? C4GenConfig.Parse(configSnapshot, configDir ?? "")
            : configPath is not null && File.Exists(configPath) ? C4GenConfig.Load(configPath)
            : new C4GenConfig();
        if (configDir is not null) config.BaseDirectory = configDir;
        var detected = rootDir is not null && Directory.Exists(rootDir)
            ? AnalyzerDiscovery.Detect(rootDir, config, [rootDir], manifests.Values.Select(x => x.Manifest).ToList())
                .ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, DetectedAnalyzer>(StringComparer.OrdinalIgnoreCase);

        var ids = manifests.Keys.Concat(config.Analyzers.Keys).Append("dotnet").Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? "" : id, StringComparer.OrdinalIgnoreCase);

        var rows = new List<AnalyzerRow>();
        var lastRun = outDir is null ? null : RunLog.Read(outDir);
        foreach (var id in ids)
        {
            var hasManifest = manifests.TryGetValue(id, out var installed);
            var settings = config.Analyzers.GetValueOrDefault(id);
            var isDotnet = id.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
            var manifestPath = settings?.Manifest is { Length: > 0 } m && configDir is not null ? Path.GetFullPath(Path.Combine(configDir, m)) : installed.Path;
            var manifest = settings?.Manifest is { Length: > 0 } && File.Exists(manifestPath) ? TryManifest(manifestPath) : installed.Manifest;
            var fromFragment = settings?.Fragment is { Length: > 0 };

            var found = detected.GetValueOrDefault(id);
            var enabled = found?.Enabled ?? (isDotnet ? settings?.Enabled ?? true : settings is { Enabled: true });
            var source = fromFragment ? $"готовый фрагмент: {settings!.Fragment}"
                : isDotnet ? "встроенный (c4gen-dotnet)"
                : hasManifest ? "процесс: " + string.Join(' ', manifest?.Command ?? [])
                : "—";
            var (state, tone) = enabled
                ? fromFragment || isDotnet || manifest is not null
                    ? (found?.Detected == true ? "участвует — " + found.Reason : "подключён в c4gen.json", "on")
                    : ("нет манифеста", "error")
                : settings is not null ? ("выключен", "off")
                : (found?.Reason ?? "в папке не найдено", "idle");

            // доверие: поставка — без вопросов; остальные — по отпечатку манифеста и исполняемого файла
            var trust = isDotnet || fromFragment || manifest is null ? ""
                : manifest.Directory is { } dir && Path.GetFullPath(dir).StartsWith(Path.GetFullPath(bundledRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? "поставка"
                    : AnalyzerTrust.Hash(manifest) is { } hash && AnalyzerTrust.Load().Any(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase) && t.Hash == hash)
                        ? "доверен"
                        : "не доверен";

            var row = new AnalyzerRow
            {
                Id = id,
                Name = manifest?.Name is { Length: > 0 } name ? name : id,
                Version = manifest?.Version,
                Source = source,
                State = state,
                Tone = tone,
                Manifest = manifest,
                Description = manifest?.Description,
                ManifestPath = manifestPath,
                Trust = trust,
                Enabled = enabled,
                Current = settings?.Settings?.DeepClone() as JsonObject,
            };
            if (manifest is not null)
            {
                row.Schema = AnalyzerSettingsForm.Load(manifest, out var schemaProblem);
                row.SettingsProblem = schemaProblem;
            }
            if (trust == "не доверен" && enabled && !fromFragment)
            {
                row.Details.Add("Не запустится, пока ему не доверят: это исполняемый код не из поставки c4gen. Проверьте папку и нажмите «Доверять».");
                row.Tone = "error";
            }

            var fragmentPath = outDir is null ? null : Path.Combine(outDir, ".c4gen", "fragments", $"{id}.fragment.json");
            if (fragmentPath is not null && File.Exists(fragmentPath))
            {
                try
                {
                    var fragment = ProtocolJson.ReadFragmentFile(fragmentPath);
                    var issues = FragmentValidator.Validate(fragment, manifest);
                    row.Details.AddRange(issues.Select(i => (i.IsError ? "ошибка: " : "предупреждение: ") + $"{i.Path}: {i.Message}"));
                    row.Details.AddRange(fragment.Diagnostics.Select(d => $"{d.Level}: {d.Message}" + (d.File is null ? "" : $" ({d.File}{(d.Line > 0 ? ":" + d.Line : "")})")));
                    if (fragment.Analyzer.Version is { Length: > 0 } v) row.Version = v;
                    if (issues.Any(i => i.IsError))
                    {
                        row.State = "фрагмент с ошибками";
                        row.Tone = "error";
                    }
                    row.FragmentPath = fragmentPath;
                    row.LastRun = File.GetLastWriteTime(fragmentPath).ToString("dd.MM.yyyy HH:mm");
                    row.Units = fragment.Units.Count;
                    row.Elements = fragment.Elements.Count;
                    row.Relations = fragment.Relations.Count;
                    row.Contracts = fragment.Provides.Count + fragment.Requires.Count;
                    row.Findings = fragment.Findings.Count;
                }
                catch (Exception ex) when (ex is ProtocolException or IOException)
                {
                    row.Details.Add("фрагмент не читается: " + ex.Message);
                }
            }
            else if (lastRun?.Analyzers.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) is { Enabled: true } ran)
            {
                // обычный режим: .NET собран движком без фрагмента — время и счётчики из журнала запуска
                row.LastRun = lastRun.Time.ToString("dd.MM.yyyy HH:mm");
                row.HasCounts = ran.Mode == "engine";
                row.Units = ran.Units;
                row.Elements = ran.Elements;
                row.Relations = ran.Relations;
                if (ran.Mode == "engine")
                    row.Details.Add("Собран прямым движком (--analyzers=legacy): фрагмента нет. В обычном режиме .NET отдаёт фрагмент, как остальные анализаторы.");
            }
            else if (isDotnet && enabled)
            {
                row.Details.Add("Фрагмента ещё нет: запустите генерацию — .NET, как и остальные анализаторы, отдаст фрагмент в .c4gen/fragments.");
            }
            if (!enabled && hasManifest && settings is null)
                row.Details.Add($"В папке профиля нет его файлов ({string.Join(", ", manifest?.Detect?.Files ?? [])}). Подключить явно — переключатель в списке или настройки во вкладке «Настройки».");
            if (row.SettingsProblem is not null) row.Details.Add("настройки: " + row.SettingsProblem);
            rows.Add(row);
        }

        if (broken.Count > 0)
            rows.Add(new AnalyzerRow
            {
                Id = "?",
                Name = "Битые манифесты",
                Source = "—",
                State = $"{broken.Count} не читаются",
                Tone = "error",
                Details = broken,
            });
        return rows;
    }

    private static AnalyzerManifest? TryManifest(string path)
    {
        try
        {
            return ProtocolJson.ReadManifestFile(path);
        }
        catch (ProtocolException)
        {
            return null;
        }
    }

    // ================================================================== форма настроек

    /// <summary>
    /// Одно поле формы → модель конфига редактора (analyzers.&lt;id&gt;.settings.&lt;путь&gt;); сохранение — общей полосой
    /// (0.7.17). Список не перечитывается: фокус и набор в поле не сбиваются.
    /// </summary>
    private string? ApplySetting(string id, string path, JsonNode? value)
    {
        if (profile() is null) return "профиль не выбран";
        var edit = editConfig(c => ConfigChanges.SetAnalyzerSetting(c, id, path, value));
        if (edit.Kind == ConfigEditKind.Refused) return "не изменено: " + edit.Problem;
        if (Analyzers.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) is { } row)
            row.Current = AnalyzerSettingsForm.Set(row.Current, path, value?.DeepClone());
        ShowChanges();
        return null;
    }

    /// <summary>Несохранённые пути анализаторов («analyzers.dotnet.settings.configFiles: … → …») — задаёт окно по полосе состояния.</summary>
    public Func<IEnumerable<string>>? UnsavedPaths { get; set; }

    /// <summary>Ключ (путь в settings анализатора) или вложенный в него — среди несохранённых.</summary>
    internal static bool IsUnder(string change, string id, string path)
    {
        var prefix = $"analyzers.{id}.settings.{path}";
        return change.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (change.Length == prefix.Length || change[prefix.Length] is ':' or '.' or '[' or ' ');
    }

    /// <summary>Поле проверки кода (Sonar) у .NET: правится в «Качество › Настройки» (0.7.26), в форме анализатора его нет.</summary>
    private static bool IsCodeAnalysis(string id, SettingField field) =>
        CodeAnalysisSettings.IsKey(id, "settings", field.Path);

    private const string CodeAnalysisNote =
        "Пакеты и правила проверки кода (Sonar) настраиваются в «Качество › Настройки»: там же проверку запускают. Ключи остаются в analyzers.dotnet.settings.";

    /// <summary>Открыть «Качество › Настройки» — задаёт окно.</summary>
    public Action? OpenCodeAnalysisRequested { get; set; }

    [RelayCommand]
    private void OpenCodeAnalysis() => OpenCodeAnalysisRequested?.Invoke();

    private SettingGroupViewModel? codeAnalysis;
    private string? codeAnalysisConfig;

    /// <summary>
    /// Форма проверки кода для «Качество › Настройки»: поля схемы .NET по ключам <see cref="CodeAnalysisSettings.Keys"/>, запись —
    /// тем же путём, что форма анализатора. null — схемы .NET нет (анализатор не установлен рядом с worker).
    /// </summary>
    public SettingGroupViewModel? CodeAnalysisForm()
    {
        var configPath = profile()?.EffectiveConfigPath;
        if (codeAnalysis is not null && codeAnalysisConfig == configPath)
        {
            ShowChanges();
            return codeAnalysis;
        }
        var id = FragmentBridge.AnalyzerId;
        var manifest = Analyzers.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))?.Manifest
            ?? Installed(ManifestRoots(), []).GetValueOrDefault(id).Manifest;
        if (manifest is null) return null;
        var fields = AnalyzerSettingsForm.Load(manifest, out _).SelectMany(g => g.Fields)
            .Where(f => CodeAnalysisSettings.IsKey(id, "settings", f.Path))
            .OrderBy(f => CodeAnalysisSettings.Keys.ToList().IndexOf(f.Path)).ToList();
        if (fields.Count == 0) return null;
        var current = configPath is null ? null : editorConfig(configPath)?.Analyzers.GetValueOrDefault(id)?.Settings;
        codeAnalysis = new SettingGroupViewModel("Проверка кода",
            fields.Select(f => new SettingFieldViewModel(f, AnalyzerSettingsForm.Value(current, f), (path, value) => ApplySetting(id, path, value))).ToList(), null);
        codeAnalysisConfig = configPath;
        ShowChanges();
        return codeAnalysis;
    }

    // ================================================================== вкладки

    /// <summary>0 — «Обзор», 1 — «Настройки», 2 — «Диагностика»; общая для всех анализаторов.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverview), nameof(IsSettings), nameof(IsDiagnostics))]
    private int selectedTab;

    public bool IsOverview => SelectedTab is not (1 or 2);
    public bool IsSettings => SelectedTab == 1;
    public bool IsDiagnostics => SelectedTab == 2;

    partial void OnSelectedTabChanged(int value)
    {
        if (value < 0) SelectedTab = 0;
    }

    /// <summary>Итог правки конфига — в сообщение; список перечитывается и при отказе (переключатель в строке вернётся).</summary>
    private void Report(string name, string what, ConfigEditResult edit)
    {
        notify(edit.Kind switch
        {
            ConfigEditKind.Pending => $"{name}: {what} — в конфиге, не сохранено: «Сохранить» внизу окна, Ctrl+S или F5.",
            _ => $"{name}: {what} — не изменено: {edit.Problem}",
        });
        _ = RefreshAsync();
    }

    /// <summary>Выключить/включить анализатор в этом профиле (analyzers.&lt;id&gt;.enabled).</summary>
    [RelayCommand]
    private void ToggleEnabled(AnalyzerRow? row)
    {
        row ??= SelectedAnalyzer;
        if (row is null || profile() is null) return;
        var enable = !row.Enabled;
        Report(row.Name, enable ? "включён" : "выключен", editConfig(c => ConfigChanges.SetAnalyzerEnabled(c, row.Id, enable)));
    }

    // ================================================================== доверие

    [RelayCommand]
    private void Trust(AnalyzerRow? row)
    {
        row ??= SelectedAnalyzer;
        if (row?.Manifest is not { } manifest) return;
        var answer = MessageBox.Show(
            $"Анализатор «{row.Name}» ({row.Id}) — исполняемый код не из поставки c4gen:\n\n{manifest.Directory}\nкоманда: {string.Join(' ', manifest.Command)}\n\n" +
            "Он будет запускаться при генерации с правами вашей учётной записи. Доверять, только если знаете, откуда он. Доверять?",
            "c4gen — доверие к анализатору", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        AnalyzerTrust.Trust(manifest);
        notify($"{row.Name}: доверие записано. Изменится манифест или исполняемый файл — спросим снова.");
        _ = RefreshAsync();
    }

    [RelayCommand]
    private void Revoke(AnalyzerRow? row)
    {
        row ??= SelectedAnalyzer;
        if (row is null) return;
        if (AnalyzerTrust.Revoke(row.Id)) notify($"{row.Name}: доверие отозвано.");
        _ = RefreshAsync();
    }

    // ================================================================== файлы

    [RelayCommand]
    private void OpenFragment(AnalyzerRow? row)
    {
        if ((row ?? SelectedAnalyzer)?.FragmentPath is { } path && File.Exists(path)) Shell.OpenFile(path);
    }

    [RelayCommand]
    private void OpenManifest(AnalyzerRow? row)
    {
        if ((row ?? SelectedAnalyzer)?.ManifestPath is { } path && File.Exists(path)) Shell.OpenFile(path);
    }

    [RelayCommand]
    private void OpenAnalyzersFolder()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "c4gen", "analyzers");
        Directory.CreateDirectory(folder);
        Shell.OpenFolder(folder);
    }
}
