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

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Поле формы настроек анализатора — из JSON Schema его манифеста (config.schema).</summary>
public sealed partial class AnalyzerSetting : ObservableObject
{
    public required string Name { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    /// <summary>text | number | bool | enum | list (массив строк, по одной на строку) | json (объекты и массивы объектов).</summary>
    public required string Kind { get; init; }
    public List<string> Options { get; init; } = [];
    public string? Default { get; init; }

    [ObservableProperty]
    private string text = "";

    [ObservableProperty]
    private bool flag;

    public bool IsText => Kind is "text" or "number";
    public bool IsBool => Kind == "bool";
    public bool IsEnum => Kind == "enum";
    /// <summary>Многострочное поле: список (по значению на строку) или JSON.</summary>
    public bool IsMultiline => Kind is "list" or "json";
    public string Hint => Default is null ? Description ?? "" : $"{Description} По умолчанию: {Default}.".Trim();
}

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
    public List<AnalyzerSetting> Settings { get; set; } = [];
    public bool HasSettings => Settings.Count > 0;
    public bool HasDetails => Details.Count > 0;
    /// <summary>Счётчики есть: из фрагмента или из журнала запуска (.NET в обычном режиме).</summary>
    public bool HasCounts { get; set; }
    public string Counts => FragmentPath is null && !HasCounts ? "—" : $"{Units} ед. · {Elements} эл. · {Relations} св. · {Contracts} контр. · {Findings} нах.";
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
        foreach (var row in Analyzers) row.HasChanges = HasChanges?.Invoke(row.Id) == true;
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
        var bundled = BundledRoot();
        IsLoading = true;
        try
        {
            var rows = await Task.Run(() => Load(ManifestRoots().ToList(), bundled, configPath, snapshot, outDir, rootDir));
            Analyzers.Clear();
            foreach (var row in rows)
            {
                row.HasChanges = HasChanges?.Invoke(row.Id) == true;
                Analyzers.Add(row);
            }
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
                Settings = manifest is null ? [] : SettingsForm(manifest, settings?.Settings),
            };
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
                row.Details.Add($"В папке профиля нет его файлов ({string.Join(", ", manifest?.Detect?.Files ?? [])}). Подключить явно — заполните настройки ниже и сохраните.");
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

    /// <summary>Поля по JSON Schema из config.schema манифеста: строки, числа, флаги, перечисления, списки строк, JSON (объекты).</summary>
    internal static List<AnalyzerSetting> SettingsForm(AnalyzerManifest manifest, JsonObject? current)
    {
        if (manifest.Config?.Schema is not { Length: > 0 } schemaFile || manifest.Directory is null) return [];
        var path = Path.Combine(manifest.Directory, schemaFile);
        if (!File.Exists(path)) return [];
        JsonObject? properties;
        try
        {
            properties = JsonNode.Parse(File.ReadAllText(path))?["properties"] as JsonObject;
        }
        catch (JsonException)
        {
            return [];
        }
        if (properties is null) return [];

        var form = new List<AnalyzerSetting>();
        foreach (var (name, node) in properties)
        {
            if (node is not JsonObject property) continue;
            string? Text(string key) => property[key] is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
            var type = Text("type");
            var options = property["enum"] is JsonArray values ? values.Select(v => v?.ToString() ?? "").ToList() : [];
            var itemType = property["items"] is JsonObject items && items["type"] is JsonValue it && it.TryGetValue<string>(out var t) ? t
                : property["items"] is JsonObject { } enumItems && enumItems["enum"] is JsonArray ? "string" : null;
            var kind = options.Count > 0 ? "enum" : type switch
            {
                "boolean" => "bool",
                "integer" or "number" => "number",
                "string" => "text",
                "array" when itemType == "string" => "list",
                "array" or "object" => "json",
                _ => null,
            };
            if (kind is null) continue;
            var setting = new AnalyzerSetting
            {
                Name = name,
                Title = Text("title") ?? name,
                Description = Text("description"),
                Kind = kind,
                Options = options,
                Default = property["default"]?.ToJsonString().Trim('"'),
            };
            var value = current?[name];
            if (kind == "bool") setting.Flag = value is JsonValue b && b.TryGetValue<bool>(out var flag) ? flag : setting.Default == "true";
            else if (kind == "list") setting.Text = value is JsonArray array ? string.Join("\n", array.Select(x => x?.ToString() ?? "")) : "";
            else if (kind == "json") setting.Text = value?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "";
            else setting.Text = value?.ToJsonString().Trim('"') ?? "";
            form.Add(setting);
        }
        return form;
    }

    /// <summary>Настройки в конфиг редактора: analyzers.&lt;id&gt;.settings (остальной конфиг не трогается).</summary>
    [RelayCommand]
    private void SaveSettings(AnalyzerRow? row)
    {
        row ??= SelectedAnalyzer;
        if (row is null || profile() is null) return;
        try
        {
            var settings = new JsonObject();
            foreach (var s in row.Settings)
            {
                if (s.IsBool)
                {
                    if (s.Flag || s.Default == "true") settings[s.Name] = s.Flag;
                }
                else if (s.Kind == "list")
                {
                    var lines = s.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length > 0) settings[s.Name] = new JsonArray(lines.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray());
                }
                else if (s.Kind == "json")
                {
                    if (string.IsNullOrWhiteSpace(s.Text)) continue;
                    try
                    {
                        settings[s.Name] = JsonNode.Parse(s.Text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    }
                    catch (JsonException ex)
                    {
                        notify($"{row.Name}: поле «{s.Title}» — не JSON ({ex.Message}). Настройки не записаны.");
                        return;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(s.Text))
                {
                    settings[s.Name] = s.Kind == "number" && double.TryParse(s.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                        ? JsonValue.Create(number)
                        : JsonValue.Create(s.Text.Trim());
                }
            }
            // ключи, которых нет в форме (массивы, объекты, чужие), сохраняются как были
            var formKeys = row.Settings.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            Report(row.Name, $"настройки (analyzers.{row.Id}.settings)",
                editConfig(c => ConfigChanges.SetAnalyzerSettings(c, row.Id, settings, formKeys)));
        }
        catch (JsonException ex)
        {
            notify($"{row.Name}: настройки не записаны — {ex.Message}");
        }
    }

    /// <summary>Итог правки конфига — в сообщение; применённая правка перечитывает список.</summary>
    private void Report(string name, string what, ConfigEditResult edit)
    {
        notify(edit.Kind switch
        {
            ConfigEditKind.Pending => $"{name}: {what} — в конфиге, не сохранено: «Сохранить» внизу окна, Ctrl+S или F5.",
            _ => $"{name}: {what} — не изменено: {edit.Problem}",
        });
        if (edit.Kind != ConfigEditKind.Refused) _ = RefreshAsync();
    }

    /// <summary>Выключить/включить анализатор в этом профиле (analyzers.&lt;id&gt;.enabled).</summary>
    [RelayCommand]
    private void ToggleEnabled(AnalyzerRow? row)
    {
        row ??= SelectedAnalyzer;
        if (row is null || profile() is null) return;
        var enable = row.Tone is "off" or "idle";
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
