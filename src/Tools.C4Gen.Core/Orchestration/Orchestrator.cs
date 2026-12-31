using System.Text.Json.Nodes;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Orchestration;

/// <summary>
/// Сборка модели через анализаторы (протокол v1). Участники — <see cref="AnalyzerDiscovery"/>: найденные в папке профиля
/// и подключённые в разделе analyzers. dotnet отдаёт факты, модель по ним строит ModelBuilder; остальные (готовый фрагмент
/// или процесс по манифесту) вливаются через <see cref="NativeImporter"/>; дальше — <see cref="C4GenEngine.Emit"/>.
/// Фрагменты сохраняются в &lt;out&gt;/.c4gen/fragments — их можно проверить командами validate-fragment и link.
/// </summary>
public static class Orchestrator
{
    public static EngineResult Run(EngineOptions options, IProgress<EngineProgress>? progress, CancellationToken ct)
    {
        if (options.Inputs.Count == 0) throw new C4GenException("Не указана папка профиля.");
        var rootDir = C4GenEngine.RootOf(options);
        var (config, configPath) = C4GenEngine.LoadConfig(options.ConfigPath, rootDir);
        options.ApplyEnvironment(config);
        // Анализатор перечитывает файл. Зафиксировать тот же выбор, что попадёт в снимок.
        options = options with { EnvironmentOverride = config.Scan.Environment ?? "" };
        var outDir = C4GenEngine.ResolveOutputDir(options);

        var participants = AnalyzerDiscovery.Detect(rootDir, config, options.Inputs);
        if (participants.All(a => !a.Enabled)) throw new C4GenException(AnalyzerDiscovery.NothingFound(rootDir, participants));
        var dotnetOn = participants.Any(a => a.IsDotnet && a.Enabled);
        var inputs = new List<NativeImporter.Input>();
        var natives = new List<NativeImporter.Input>();
        AnalysisResult analysis;
        var warnings = new List<string>();
        var baseDir = configPath is null ? rootDir : Path.GetDirectoryName(Path.GetFullPath(configPath))!;

        // кто что берёт у dotnet (manifest.replaces): фронты — анализатору node, если он включён и ему доверяют
        var manifests = participants.Where(a => a.Enabled && !a.IsDotnet)
            .ToDictionary(a => a.Id, a => ManifestOf(a, baseDir), StringComparer.OrdinalIgnoreCase);
        var handedOver = participants.Where(a => a.Enabled && !a.IsDotnet)
            .Select(a => (Participant: a, Manifest: manifests[a.Id]))
            .Where(x => x.Manifest is not null && (x.Participant.Settings?.Fragment is { Length: > 0 } || AnalyzerTrust.IsTrusted(x.Manifest)))
            .SelectMany(x => x.Manifest!.ReplacedSources(FragmentBridge.AnalyzerId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        options = options with { HandedOver = options.HandedOver.Concat(handedOver).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };

        // правила проекта, проход 1: override и classify_messages нужны ModelBuilder до построения связей
        var ruleFiles = RuleFilesOf(config, options, baseDir, rootDir);
        var limits = RuleRunner.Limits(config.Rules);
        var declared = ruleFiles.Count > 0 ? RuleRunner.Declare(ruleFiles, config.Directives, limits, ct) : null;
        foreach (var (what, at) in config.Directives.Declared)
            progress?.Report(new EngineProgress(EngineStage.Resolve, $"Правило {at}: {what}"));

        if (dotnetOn)
        {
            var fragment = options.Analyzers == AnalyzerMode.Process
                ? RunProcess(FindManifest(FragmentBridge.AnalyzerId), options, rootDir, outDir, null, progress, ct)
                : RunInProcess(options, progress, ct);
            Check(fragment, options, outDir, warnings);
            analysis = FragmentBridge.Import(fragment, config, configPath, rootDir, outDir, progress);
            inputs.Add(new NativeImporter.Input(fragment, FindManifest(FragmentBridge.AnalyzerId)));
        }
        else analysis = Empty(config, configPath, rootDir, outDir);

        // остальные анализаторы: готовый фрагмент из файла или процесс по манифесту
        foreach (var participant in participants.Where(a => a.Enabled && !a.IsDotnet))
        {
            ct.ThrowIfCancellationRequested();
            var id = participant.Id;
            var settings = participant.Settings ?? new Config.AnalyzerConfig();
            progress?.Report(new EngineProgress(EngineStage.Analyze, $"{participant.Name}: {participant.Reason}"));
            var manifest = manifests[id];
            Fragment fragment;
            if (settings.Fragment is { Length: > 0 } file)
            {
                var path = Path.GetFullPath(Path.Combine(baseDir, file));
                progress?.Report(new EngineProgress(EngineStage.Analyze, $"{id}: фрагмент {path}"));
                if (!File.Exists(path)) throw new C4GenException($"Анализатор {id}: фрагмент {path} не найден.");
                fragment = ProtocolJson.ReadFragmentFile(path);
            }
            else if (manifest is not null)
            {
                // исполняемый код не из поставки — только с доверием
                if (!AnalyzerTrust.IsTrusted(manifest))
                {
                    warnings.Add(AnalyzerTrust.NotTrustedMessage(manifest));
                    continue;
                }
                fragment = RunProcess(manifest, options, rootDir, outDir, SettingsFor(manifest, settings.Settings, config, warnings), progress, ct);
            }
            else throw new C4GenException($"Анализатор {id}: нет ни fragment, ни манифеста {AnalyzerManifest.FileName} (analyzers/{id}/ рядом с c4gen или поле manifest).");

            if (!string.Equals(fragment.Analyzer.Id, id, StringComparison.OrdinalIgnoreCase))
                warnings.Add($"Анализатор {id}: фрагмент подписан как {fragment.Analyzer.Id}");
            Check(fragment, options, outDir, warnings, manifest);
            Localize(fragment, rootDir);
            var input = new NativeImporter.Input(fragment, manifest);
            inputs.Add(input);
            natives.Add(input);
        }

        // правила проекта, проход 2: ещё один фрагмент, последним — его связи ссылаются на элементы всех анализаторов
        RulesRun? rulesRun = null;
        var snapshot = ruleFiles.Count > 0 || options.PreviewQuality || Templates.TemplateQuality.NeedsFacts(config, rootDir)
            ? RuleSnapshot.Build(analysis.Model, inputs.Select(i => i.Fragment).ToList(), rootDir) : null;
        if (ruleFiles.Count > 0)
        {
            progress?.Report(new EngineProgress(EngineStage.Resolve, $"Правила проекта: {ruleFiles.Count}"));
            rulesRun = RuleRunner.Run(snapshot!, ruleFiles, limits, declared, ct);
            var version = typeof(Orchestrator).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            var fragment = rulesRun.ToFragment(version);
            if (!options.Check) ProtocolJson.WriteFile(FragmentPath(outDir, RuleRunner.AnalyzerId), fragment);
            if (fragment.Relations.Count + fragment.Provides.Count + fragment.Requires.Count + fragment.Elements.Count > 0)
            {
                var rules = new NativeImporter.Input(fragment, null);
                inputs.Add(rules);
                natives.Add(rules);
            }
        }
        else if (config.Rules.Enabled)
            options.RulesReport?.Invoke(new RulesRun(new RuleSnapshot { RootDir = rootDir }));
        // override/classify_messages — и для контрактов других экосистем
        RuleRunner.ApplyDirectives(config.Directives, inputs.Select(i => i.Fragment));

        IReadOnlyDictionary<string, C4Element>? byRef = null;
        if (natives.Count > 0)
        {
            var merged = NativeImporter.Merge(analysis.Model, config, natives, inputs, dotnetOn ? analysis.Diagnostics.Warnings : null);
            warnings.AddRange(merged.Warnings);
            foreach (var (find, place) in merged.FindPlaces) analysis.Diagnostics.Match(find, place);
            // elements[…] и resources[].uses, которые .NET не нашёл, нашлись у других анализаторов — их предупреждения сняты
            analysis.Diagnostics.Warnings.RemoveAll(w => merged.Resolved.Contains(w));
            // вызовы фронтов без адресата — та же находка API001, что у фронтов .NET
            foreach (var (front, path) in merged.UnmatchedFrontendCalls)
                Diagnostics.AddTo(analysis.Diagnostics.UnmatchedFrontendCalls, front, path);
            foreach (var (element, entry) in merged.WeakDropped)
                Diagnostics.AddTo(analysis.Diagnostics.WeakFrontendStrings, element, entry);
            if (merged.Findings.Count > 0)
                analysis = analysis.With(merged.Findings);
            byRef = merged.Elements;
        }

        if (rulesRun is not null)
        {
            // поправки правил — по окончательной модели: unrelate, tag, describe
            rulesRun.ApplyCorrections(analysis.Model, byRef);
            warnings.AddRange(rulesRun.Warnings());
            options.RulesReport?.Invoke(rulesRun);
            analysis = analysis.With(rulesRun);
        }

        analysis.Diagnostics.Warnings.AddRange(warnings);
        SourceRuns.Collect(analysis, participants, natives, byRef);
        var result = C4GenEngine.Emit(analysis, options, progress);
        result.QualitySnapshot = snapshot;
        return result;
    }

    /// <summary>Файлы правил: rules test --only, rules facts (одно правило из командной строки) или rules.files.</summary>
    private static List<RuleFile> RuleFilesOf(Config.C4GenConfig config, EngineOptions options, string baseDir, string rootDir)
    {
        if (options.Check && options.PreviewFiles is { } preview) return [.. preview];
        if (options.RulesInline is { } inline) return [inline];
        return config.Rules.Enabled ? RuleRunner.FindFiles(config.Rules, baseDir, rootDir, options.RulesOnly) : [];
    }

    /// <summary>Манифест участника: поле manifest в c4gen.json, найденный при поиске или из поставки.</summary>
    private static AnalyzerManifest? ManifestOf(DetectedAnalyzer participant, string baseDir) =>
        participant.Settings?.Manifest is { Length: > 0 } m
            ? ProtocolJson.ReadManifestFile(Path.GetFullPath(Path.Combine(baseDir, m)))
            : participant.Manifest ?? FindManifest(participant.Id);

    /// <summary>
    /// Раздел настроек анализатора и его источники из реестра: пути источников (абсолютные, «/») ложатся в настройку,
    /// которую назвал вид источника в манифесте (sources[].setting), исключения источников — в exclude. Заданные в
    /// analyzers.&lt;id&gt;.settings значения источники дополняют, а не заменяют. Без источников — настройки как есть.
    /// </summary>
    internal static JsonObject? SettingsFor(AnalyzerManifest manifest, JsonObject? settings, Config.C4GenConfig config, List<string>? warnings = null)
    {
        var sources = config.SourcesOf(manifest.Id).ToList();
        if (sources.Count == 0) return settings;

        var result = settings is null ? new JsonObject() : (JsonObject)settings.DeepClone();
        foreach (var group in sources.GroupBy(s => manifest.PresetFor(s.Kind)))
        {
            var preset = group.Key;
            if (preset?.Setting is not { Length: > 0 } key)
            {
                warnings?.Add($"Источники {string.Join(", ", group.Select(s => s.DisplayId))}: у анализатора {manifest.Id} нет вида " +
                              $"«{group.First().Kind ?? "(по умолчанию)"}» с настройкой для путей — источник не передан.");
                continue;
            }
            // маски не нормализуем через GetFullPath (* в пути) — только приклеиваем папку конфига
            var paths = group.Select(s => (Path.IsPathRooted(s.Path) || config.BaseDirectory.Length == 0 ? s.Path : Path.Combine(config.BaseDirectory, s.Path)).Replace('\\', '/')).ToList();
            if (preset.Multiple)
            {
                var list = result[key] as JsonArray ?? new JsonArray();
                if (list.Parent is null) result[key] = list;
                foreach (var path in paths.Where(p => !list.Any(x => x?.ToString() == p)))
                    list.Add((JsonNode?)JsonValue.Create(path));
            }
            else
            {
                if (result[key] is null) result[key] = paths[0];
                if (paths.Count > 1 || result[key]?.ToString() != paths[0])
                    warnings?.Add($"Анализатор {manifest.Id}: {key} — один путь, взят {result[key]}; лишние источники: {string.Join(", ", paths.Where(p => p != result[key]?.ToString()))}.");
            }
        }
        var exclude = sources.SelectMany(s => s.Exclude).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (exclude.Count > 0)
        {
            var list = result["exclude"] as JsonArray ?? new JsonArray();
            if (list.Parent is null) result["exclude"] = list;
            foreach (var mask in exclude.Where(m => !list.Any(x => x?.ToString() == m)))
                list.Add((JsonNode?)JsonValue.Create(mask));
        }
        return result;
    }

    private static void Check(Fragment fragment, EngineOptions options, string outDir, List<string> warnings, AnalyzerManifest? manifest = null)
    {
        var issues = FragmentValidator.Validate(fragment, manifest);
        var errors = issues.Where(i => i.IsError).ToList();
        if (errors.Count > 0)
            throw new C4GenException($"Фрагмент {fragment.Analyzer.Id} не прошёл проверку:\n" + string.Join("\n", errors.Take(20)));
        if (!options.Check) ProtocolJson.WriteFile(FragmentPath(outDir, fragment.Analyzer.Id), fragment);
        foreach (var warning in issues.Where(i => !i.IsError)) warnings.Add($"Фрагмент {fragment.Analyzer.Id}: {warning.Path}: {warning.Message}");
    }

    /// <summary>
    /// Пути доказательств и находок фрагмента записаны относительно его root (папка модов, workspace…), а Desktop,
    /// отчёт и качество открывают файлы относительно папки профиля. Переводим: внутри профиля — относительный путь
    /// от профиля, снаружи — абсолютный. Фрагмент на диске (.c4gen/fragments) остаётся как прислал анализатор.
    /// </summary>
    internal static void Localize(Fragment fragment, string rootDir)
    {
        var root = Environment.ExpandEnvironmentVariables(fragment.Root ?? "").Trim();
        if (root.Length == 0 || !Path.IsPathRooted(root)) return; // «.» и относительный root — уже от профиля
        string Local(string file)
        {
            if (string.IsNullOrWhiteSpace(file) || Path.IsPathRooted(file) || file.Contains("://", StringComparison.Ordinal)) return file;
            var full = Path.GetFullPath(Path.Combine(root, file));
            var relative = Path.GetRelativePath(rootDir, full);
            return (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? full : relative).Replace('\\', '/');
        }
        List<EvidenceRef> All(List<EvidenceRef> list) => list.Select(e => e with { File = Local(e.File) }).ToList();

        foreach (var unit in fragment.Units)
        {
            foreach (var d in unit.DependsOn.Where(d => d.Evidence is not null)) d.Evidence = d.Evidence! with { File = Local(d.Evidence!.File) };
        }
        foreach (var r in fragment.Relations) r.Evidence = All(r.Evidence);
        foreach (var p in fragment.Provides) p.Evidence = All(p.Evidence);
        foreach (var r in fragment.Requires) r.Evidence = All(r.Evidence);
        foreach (var r in fragment.Resources) r.Evidence = All(r.Evidence);
        foreach (var f in fragment.Findings.Where(f => f.File is { Length: > 0 })) f.File = Local(f.File!);
        foreach (var d in fragment.Diagnostics.Where(d => d.File is { Length: > 0 })) d.File = Local(d.File!);
    }

    /// <summary>Репозиторий без .NET (dotnet выключен): пустая модель, всё приходит от других анализаторов.</summary>
    private static AnalysisResult Empty(Config.C4GenConfig config, string? configPath, string rootDir, string outDir) => new()
    {
        RootDir = rootDir,
        OutputDir = outDir,
        ConfigPath = configPath,
        Config = config,
        LandscapeName = C4GenEngine.LandscapeName(config, rootDir),
        Model = new C4Model { Title = C4GenEngine.LandscapeName(config, rootDir) },
        Diagnostics = new Diagnostics(),
        Projects = new Dictionary<string, ProjectInfo>(),
        Solutions = [],
        FromAnalyzers = true,
        ImportedFindings = [],
    };

    public static string FragmentPath(string outDir, string analyzerId) => Path.Combine(outDir, ".c4gen", "fragments", $"{analyzerId}.fragment.json");

    /// <summary>
    /// Анализатор в этом процессе, но фрагмент проходит JSON туда и обратно — ровно то, что пришло бы из c4gen-dotnet.
    /// Так протокол проверяется без отдельного процесса (тесты, отладка).
    /// </summary>
    private static Fragment RunInProcess(EngineOptions options, IProgress<EngineProgress>? progress, CancellationToken ct)
    {
        var version = typeof(Orchestrator).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var fragment = DotnetAnalyzer.Analyze(options with { Analyzers = AnalyzerMode.Legacy }, progress, version, ct);
        return ProtocolJson.ReadFragment(ProtocolJson.Write(fragment, indented: false));
    }

    private static Fragment RunProcess(AnalyzerManifest? manifest, EngineOptions options, string rootDir, string outDir,
        JsonObject? settings, IProgress<EngineProgress>? progress, CancellationToken ct)
    {
        if (manifest is null)
            throw new C4GenException("Анализатор dotnet не найден: нет analyzers/dotnet/c4gen-analyzer.json рядом с c4gen и в %AppData%\\c4gen\\analyzers.");
        var log = new List<string>();
        var process = AnalyzerProcess.Start(manifest, rootDir, line =>
        {
            lock (log) log.Add(line);
            progress?.Report(new EngineProgress(EngineStage.Analyze, line));
        });
        try
        {
            // dotnet получает пути и флаги движка; остальные — свой раздел analyzers.<id>.settings
            var section = settings is not null ? (JsonObject)settings.DeepClone() : new JsonObject
            {
                ["inputs"] = new JsonArray(options.Inputs.Select(i => (JsonNode?)JsonValue.Create(Path.GetFullPath(i))).ToArray()),
                ["configPath"] = options.ConfigPath is null ? null : Path.GetFullPath(options.ConfigPath),
                ["outputDir"] = options.OutputDir is null ? null : Path.GetFullPath(options.OutputDir),
                ["environment"] = options.EnvironmentOverride,
                ["noCache"] = options.NoCache,
                ["check"] = options.Check,
                ["handedOver"] = new JsonArray(options.HandedOver.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            };
            var cacheDir = Path.Combine(outDir, ".c4gen", "fragments");
            process.InitializeAsync(new AnalyzerContext(rootDir, section, cacheDir), ct).GetAwaiter().GetResult();

            // кэш: тот же отпечаток входа и та же версия анализатора — прошлый фрагмент годится без анализа
            string? fingerprint = null;
            if (!options.NoCache)
            {
                fingerprint = process.FingerprintAsync(ct).GetAwaiter().GetResult();
                if (CachedFragment(FragmentPath(outDir, manifest.Id), fingerprint, manifest) is { } cached)
                {
                    progress?.Report(new EngineProgress(EngineStage.Analyze, $"{manifest.Name}: без изменений — фрагмент из кэша"));
                    return cached;
                }
            }
            var report = new Progress<AnalyzerProgress>(p =>
                progress?.Report(new EngineProgress(StageOf(p.Stage), p.Message, p.Done, p.Total)));
            var fragment = process.AnalyzeAsync(new AnalyzeOptions(options.NoCache), report, ct).GetAwaiter().GetResult();
            fragment.Fingerprint ??= fingerprint;
            return fragment;
        }
        catch (ProtocolException ex)
        {
            string tail;
            lock (log) tail = string.Join("\n", log.TakeLast(10));
            throw new C4GenException(ex.Message + (tail.Length > 0 ? "\n" + tail : ""));
        }
        finally
        {
            process.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Сохранённый фрагмент, если отпечаток совпал; иначе null. Версию своего кода анализатор включает в отпечаток сам
    /// (так делает c4gen-factorio) — после обновления анализатора кэш не подойдёт.
    /// </summary>
    internal static Fragment? CachedFragment(string path, string? fingerprint, AnalyzerManifest manifest)
    {
        if (fingerprint is null || !File.Exists(path)) return null;
        try
        {
            var cached = ProtocolJson.ReadFragmentFile(path);
            return cached.Fingerprint == fingerprint && string.Equals(cached.Analyzer.Id, manifest.Id, StringComparison.OrdinalIgnoreCase) ? cached : null;
        }
        catch (Exception ex) when (ex is ProtocolException or IOException)
        {
            return null; // битый кэш — просто анализируем заново
        }
    }

    private static EngineStage StageOf(string stage) =>
        Enum.TryParse<EngineStage>(stage, ignoreCase: true, out var parsed) ? parsed : EngineStage.Analyze;

    /// <summary>Манифесты: analyzers/*/ рядом с c4gen (поставка), затем %AppData%\c4gen\analyzers/*/.</summary>
    public static AnalyzerManifest? FindManifest(string id)
    {
        var roots = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "analyzers"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "c4gen", "analyzers"),
        };
        foreach (var root in roots.Where(r => Directory.Exists(r)))
        foreach (var file in Directory.EnumerateFiles(root, AnalyzerManifest.FileName, SearchOption.AllDirectories))
        {
            try
            {
                var manifest = ProtocolJson.ReadManifestFile(file);
                if (manifest.Id == id && manifest.Supports(Fragment.CurrentProtocol)) return manifest;
            }
            catch (ProtocolException)
            {
                // битый манифест чужого анализатора не мешает найти наш
            }
        }
        return null;
    }
}
