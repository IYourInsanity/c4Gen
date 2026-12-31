using System.Text.Json;
using Tools.C4Gen.Analysis;
using Tools.C4Gen.Building;
using Tools.C4Gen.Config;
using Tools.C4Gen.Loading;
using Tools.C4Gen.Model;
using Tools.C4Gen.Output;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Engine;

/// <summary>Что запускать. Всё необязательно: без конфига работают умолчания, без солюшенов — поиск *.slnx в корне.</summary>
public sealed record EngineOptions
{
    /// <summary>Папка или .sln/.slnx (можно несколько). Корень — первая папка или папка первого солюшена.</summary>
    public required IReadOnlyList<string> Inputs { get; init; }
    public string? ConfigPath { get; init; }
    /// <summary>null — из конфига, пустая строка — снять приоритет для этого запуска.</summary>
    public string? EnvironmentOverride { get; init; }

    internal void ApplyEnvironment(C4GenConfig config)
    {
        if (EnvironmentOverride is { } value)
            config.Scan.Environment = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public string? OutputDir { get; init; }
    /// <summary>Только проверить актуальность, ничего не писать.</summary>
    public bool Check { get; init; }
    /// <summary>Игнорировать кэш фактов.</summary>
    public bool NoCache { get; init; }
    /// <summary>Писать c4gen.snapshot.json (сырые факты по проектам).</summary>
    public bool Snapshot { get; init; }
    /// <summary>Как участвуют анализаторы. По умолчанию .NET — такой же анализатор, как остальные: фрагмент → оркестратор.</summary>
    public AnalyzerMode Analyzers { get; init; } = AnalyzerMode.InProcess;
    /// <summary>
    /// Источники, которые взяли на себя другие анализаторы (manifest.replaces «dotnet:…»): frontend — фронты ищет анализатор node.
    /// Анализатор dotnet их не разбирает; .esproj при отданном frontend тоже пропускаются — приложение покажет тот анализатор.
    /// </summary>
    public IReadOnlyList<string> HandedOver { get; init; } = [];
    /// <summary>Получить итог правил проекта (c4gen rules test): что добавил каждый файл, ключи без пары, вывод show/print.</summary>
    public Action<global::Tools.C4Gen.Rules.RulesRun>? RulesReport { get; init; }
    /// <summary>Выполнить только эти правила (имя файла без .lua или маска) — rules test --only.</summary>
    public string? RulesOnly { get; init; }
    /// <summary>Выполнить вместо файлов правил одно правило из текста (rules facts).</summary>
    public global::Tools.C4Gen.Rules.RuleFile? RulesInline { get; init; }
    /// <summary>Собрать факты для проверки черновика независимо от типа на диске.</summary>
    internal bool PreviewQuality { get; init; }
    /// <summary>Фиксированный набор текстов только для проверки в памяти.</summary>
    internal IReadOnlyList<global::Tools.C4Gen.Rules.RuleFile>? PreviewFiles { get; init; }
}

/// <summary>Этап конвейера: discover → analyze → resolve → emit.</summary>
public enum EngineStage { Discover, Analyze, Resolve, Emit, Done }

public sealed record EngineProgress(EngineStage Stage, string Message, int Current = 0, int Total = 0);

public sealed class EngineResult
{
    internal global::Tools.C4Gen.Rules.RuleSnapshot? QualitySnapshot { get; set; }
    public required string RootDir { get; init; }
    public required string OutputDir { get; init; }
    public string? ConfigPath { get; init; }
    public required C4GenConfig Config { get; init; }
    public required C4Model Model { get; init; }
    public required Diagnostics Diagnostics { get; init; }
    public required IReadOnlyDictionary<string, ProjectInfo> Projects { get; init; }
    public required IReadOnlyList<string> Solutions { get; init; }
    /// <summary>Изменённые/удалённые файлы модели (в режиме Check — те, что изменились бы).</summary>
    public required IReadOnlyList<string> Changes { get; init; }
    public int CacheHits { get; init; }
    /// <summary>Снимок модели этого запуска (для «Изменений»); null в режиме проверки.</summary>
    public string? SnapshotId { get; init; }
    public int CacheMisses { get; init; }
    /// <summary>Находки правил от анализаторов (режим анализаторов); null — правила считает QualityAnalyzer.</summary>
    public IReadOnlyList<Quality.Finding>? ImportedFindings { get; init; }
    /// <summary>Правила проекта этого запуска (null — правил нет или режим legacy): для diagnose (DIAG014) и отчёта.</summary>
    public global::Tools.C4Gen.Rules.RulesRun? Rules { get; init; }
    /// <summary>Экосистемы папки профиля: найдены ли, участвовали ли (заполняет Run).</summary>
    public IReadOnlyList<Orchestration.DetectedAnalyzer> Analyzers { get; internal set; } = [];
    /// <summary>Реестр «Элементы» против модели: статусы записей и новые элементы (заполняет Run; пишется в .c4gen/registry-state.json).</summary>
    public RegistryState? Registry { get; internal set; }
    public bool UpToDate => Changes.Count == 0;
}

/// <summary>Результат анализа без вывода: из движка v2 или собранный из фрагментов анализаторов.</summary>
public sealed class AnalysisResult
{
    public required string RootDir { get; init; }
    public required string OutputDir { get; init; }
    public string? ConfigPath { get; init; }
    public required C4GenConfig Config { get; init; }
    public required string LandscapeName { get; init; }
    public required C4Model Model { get; init; }
    public required Diagnostics Diagnostics { get; init; }
    /// <summary>В режиме анализаторов — только сведения из единиц фрагмента (без фактов).</summary>
    public required IReadOnlyDictionary<string, ProjectInfo> Projects { get; init; }
    public required IReadOnlyList<string> Solutions { get; init; }
    public int CacheHits { get; init; }
    public int CacheMisses { get; init; }
    /// <summary>Собран из фрагментов анализаторов (а не движком v2 в этом процессе).</summary>
    public bool FromAnalyzers { get; init; }
    /// <summary>Находки других анализаторов (factorio, node…) — добавляются к правилам оркестратора.</summary>
    public IReadOnlyList<Quality.Finding>? ImportedFindings { get; init; }
    /// <summary>Правила проекта этого запуска (null — не выполнялись).</summary>
    public global::Tools.C4Gen.Rules.RulesRun? Rules { get; init; }

    /// <summary>Копия с другими находками (добавились находки других анализаторов).</summary>
    public AnalysisResult With(IReadOnlyList<Quality.Finding> findings) => new()
    {
        RootDir = RootDir,
        OutputDir = OutputDir,
        ConfigPath = ConfigPath,
        Config = Config,
        LandscapeName = LandscapeName,
        Model = Model,
        Diagnostics = Diagnostics,
        Projects = Projects,
        Solutions = Solutions,
        CacheHits = CacheHits,
        CacheMisses = CacheMisses,
        FromAnalyzers = FromAnalyzers,
        ImportedFindings = findings,
        Rules = Rules,
    };

    /// <summary>Копия с итогом правил проекта.</summary>
    public AnalysisResult With(global::Tools.C4Gen.Rules.RulesRun? rules) => new()
    {
        RootDir = RootDir,
        OutputDir = OutputDir,
        ConfigPath = ConfigPath,
        Config = Config,
        LandscapeName = LandscapeName,
        Model = Model,
        Diagnostics = Diagnostics,
        Projects = Projects,
        Solutions = Solutions,
        CacheHits = CacheHits,
        CacheMisses = CacheMisses,
        FromAnalyzers = FromAnalyzers,
        ImportedFindings = ImportedFindings,
        Rules = rules,
    };
}

/// <summary>Итог работы анализатора dotnet: проекты с фактами и всё, что нужно, чтобы построить модель.</summary>
public sealed class ScanResult
{
    public required string RootDir { get; init; }
    public required string OutputDir { get; init; }
    public string? ConfigPath { get; init; }
    public required C4GenConfig Config { get; init; }
    public required string LandscapeName { get; init; }
    public required IReadOnlyList<Resource> Resources { get; init; }
    /// <summary>Диагностика до модели (солюшены, загрузка проектов, источники); модель допишет своё.</summary>
    public required Diagnostics Diagnostics { get; init; }
    public required Dictionary<string, ProjectInfo> Projects { get; init; }
    public required IReadOnlyList<string> Solutions { get; init; }
    public int CacheHits { get; init; }
    public int CacheMisses { get; init; }
}

/// <summary>
/// Режим сборки. Всегда через оркестратор: .NET — один из анализаторов (фрагмент с фактами, модель строит оркестратор).
/// Прямой движок v2 оставлен только эталоном для сравнения в тестах и для диагностики (--analyzers=legacy).
/// </summary>
public enum AnalyzerMode
{
    /// <summary>Анализатор dotnet в этом же процессе, фрагмент проходит JSON туда и обратно (по умолчанию).</summary>
    InProcess,
    /// <summary>Анализаторы — отдельные процессы по манифестам (c4gen-dotnet).</summary>
    Process,
    /// <summary>Прямой движок v2 без фрагмента — эталон для сравнения; если участвует не только .NET, всё равно оркестратор.</summary>
    Legacy,
}

public sealed class C4GenException(string message) : Exception(message);

/// <summary>
/// Весь конвейер генерации без консоли: его вызывают CLI, worker (для Desktop) и тесты.
/// MSBuildLocator должен быть зарегистрирован вызывающим ДО первого обращения к этому классу.
/// </summary>
public static class C4GenEngine
{
    public static Task<EngineResult> RunAsync(EngineOptions options, IProgress<EngineProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Run(options, progress, cancellationToken), cancellationToken);

    public static EngineResult Run(EngineOptions options, IProgress<EngineProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        // какие экосистемы есть в папке — участники оркестратора (.NET среди них на общих правах)
        if (options.Inputs.Count == 0) throw new C4GenException("Не указана папка профиля.");
        var rootDir = RootOf(options);
        var (config, _) = LoadConfig(options.ConfigPath, rootDir);
        var analyzers = Orchestration.AnalyzerDiscovery.Detect(rootDir, config, options.Inputs);
        var active = analyzers.Where(a => a.Enabled).ToList();
        if (active.Count == 0) throw new C4GenException(Orchestration.AnalyzerDiscovery.NothingFound(rootDir, analyzers));
        if (options.Analyzers == AnalyzerMode.Legacy && active.Any(a => !a.IsDotnet)) options = options with { Analyzers = AnalyzerMode.InProcess };
        EngineResult result;
        if (options.Analyzers == AnalyzerMode.Legacy)
        {
            var scan = Scan(options, progress, cancellationToken);
            var facts = options.PreviewQuality || Templates.TemplateQuality.NeedsFacts(config, rootDir)
                ? Orchestration.FragmentBridge.Capture(scan) : null;
            var analysis = BuildModel(scan, progress);
            Orchestration.SourceRuns.Collect(analysis, analyzers, [], null);
            result = Emit(analysis, options, progress);
            if (facts != null)
            {
                var fragment = Orchestration.FragmentBridge.Export(facts, analysis, typeof(C4GenEngine).Assembly.GetName().Version!.ToString(3));
                result.QualitySnapshot = Rules.RuleSnapshot.Build(analysis.Model, [fragment], rootDir);
            }
        }
        else result = Orchestration.Orchestrator.Run(options, progress, cancellationToken);
        result.Analyzers = analyzers;
        if (!options.Check)
        {
            Orchestration.RunLog.Write(result, options.Analyzers != AnalyzerMode.Legacy);
            RegistryState.Save(result.OutputDir, result.Registry!);
            ConfigKeysState.Save(result.OutputDir, ConfigKeysState.Compute(result.Projects.Values));
        }
        return result;
    }

    /// <summary>Папка профиля: первая папка из входов или папка первого солюшена.</summary>
    public static string RootOf(EngineOptions options)
    {
        var first = Path.GetFullPath(options.Inputs[0]);
        return Directory.Exists(first) ? first : Path.GetDirectoryName(first)!;
    }

    /// <summary>Название проекта: name из конфига, иначе <see cref="C4GenConfig.DefaultName"/>.</summary>
    public static string LandscapeName(C4GenConfig config, string rootDir) =>
        string.IsNullOrWhiteSpace(config.Name) ? C4GenConfig.DefaultName : config.Name;

    /// <summary>
    /// discover → analyze → resolve: солюшены, проекты, факты, модель. Ничего не пишет, кроме кэша фактов (не в режиме Check).
    /// Это ядро анализатора dotnet; оркестратор получает то же самое фрагментом.
    /// </summary>
    public static AnalysisResult Analyze(EngineOptions options, IProgress<EngineProgress>? progress = null, CancellationToken cancellationToken = default) =>
        BuildModel(Scan(options, progress, cancellationToken), progress);

    /// <summary>
    /// Модель из фактов: ModelBuilder (системы, контейнеры, «дома» библиотек, ресурсы, события, HTTP, gRPC, шлюзы, фронты).
    /// Это политика оркестратора: в режиме анализаторов она работает у него, по проектам с фактами из фрагмента dotnet.
    /// </summary>
    public static AnalysisResult BuildModel(ScanResult scan, IProgress<EngineProgress>? progress = null, bool fromAnalyzers = false)
    {
        progress?.Report(new EngineProgress(EngineStage.Resolve, "события, связи, модель"));
        var model = new ModelBuilder(scan.Config, scan.Resources, scan.Diagnostics).Build(scan.Projects, scan.LandscapeName);
        return new AnalysisResult
        {
            RootDir = scan.RootDir,
            OutputDir = scan.OutputDir,
            ConfigPath = scan.ConfigPath,
            Config = scan.Config,
            LandscapeName = scan.LandscapeName,
            Model = model,
            Diagnostics = scan.Diagnostics,
            Projects = scan.Projects,
            Solutions = scan.Solutions,
            CacheHits = scan.CacheHits,
            CacheMisses = scan.CacheMisses,
            FromAnalyzers = fromAnalyzers,
        };
    }

    /// <summary>
    /// discover → analyze: солюшены, проекты (MSBuild), фронты, факты из кода и конфигов (с кэшем).
    /// Это работа анализатора dotnet; модели здесь ещё нет.
    /// </summary>
    public static ScanResult Scan(EngineOptions options, IProgress<EngineProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        void Report(EngineStage stage, string message, int current = 0, int total = 0) =>
            progress?.Report(new EngineProgress(stage, message, current, total));

        if (options.Inputs.Count == 0) throw new C4GenException("Не указана папка профиля.");
        var firstInput = Path.GetFullPath(options.Inputs[0]);
        var rootDir = Directory.Exists(firstInput) ? firstInput : Path.GetDirectoryName(firstInput)!;

        // ---------------------------------------------------------------- discover
        var (config, configPath) = LoadConfig(options.ConfigPath, rootDir);
        options.ApplyEnvironment(config);
        var diag = new Diagnostics();
        // источники, отданные другим анализаторам, выключаются так же, как disabled в настройках .NET
        foreach (var source in options.HandedOver.Where(s => config.Scan.IsEnabled(s))) config.Scan.Disabled.Add(source);
        var resources = ResourceCatalog.Build(config.ResourceConfigs(), diag.Warnings, config.ResourceKinds);
        if (configPath is not null) diag.SourcesUsed["c4gen.json"] = 1;
        diag.Warnings.AddRange(config.LoadNotes.Select(n => "c4gen.json: " + n));

        var solutions = ResolveSolutions(options.Inputs, config, rootDir, diag.Warnings);
        if (solutions.Count == 0)
            throw new C4GenException($"В {rootDir} нет ни .slnx/.sln, ни .csproj: анализатору .NET нечего разбирать (добавьте источник dotnet или выключите анализатор).");
        if (solutions.Any(f => !IsProjectFile(f))) diag.SourcesUsed["солюшены"] = solutions.Count(f => !IsProjectFile(f));
        else diag.Warnings.Add($"Солюшена нет — взяты проекты из папки ({solutions.Count}). Солюшен в модели — «{Path.GetFileName(Path.TrimEndingDirectorySeparator(rootDir))}».");

        // имя ландшафта — профиля (name в конфиге или папка), а не солюшена: солюшены — лишь один из источников
        var landscapeName = LandscapeName(config, rootDir);
        var outDir = Path.GetFullPath(options.OutputDir
                                      ?? (config.Output is null ? null : Paths.Combine(config.BaseDirectory, config.Output))
                                      ?? Path.Combine(rootDir, "docs", "c4"));

        var entries = new List<SolutionEntry>();
        foreach (var solution in solutions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // проект без солюшена — «солюшен» с именем папки профиля (по нему работают systems[].solutions)
            var solutionEntries = IsProjectFile(solution)
                ? SolutionReader.ReadProject(solution, rootDir, Path.GetFileName(Path.TrimEndingDirectorySeparator(rootDir)))
                : SolutionReader.Read(solution);
            Report(EngineStage.Discover, $"{Path.GetFileName(solution)}: {solutionEntries.Count} проектов");
            diag.InputProjects[solution] = solutionEntries.Select(e => e.FullPath).ToList();
            entries.AddRange(solutionEntries);
        }

        var projects = ProjectLoader.LoadAll(entries, rootDir, diag.Warnings,
            message => Report(EngineStage.Discover, message), cancellationToken);
        diag.SourcesUsed[".csproj"] = projects.Count;

        // фронты у другого анализатора: .esproj (SPA в солюшене) — тоже его, иначе приложение будет на схеме дважды
        if (options.HandedOver.Contains("frontend", StringComparer.OrdinalIgnoreCase))
        {
            foreach (var esproj in projects.Values.Where(p => p.FullPath.EndsWith(".esproj", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                projects.Remove(esproj.FullPath);
                diag.Excluded[esproj.Name] = "фронт — его показывает анализатор фронтов";
            }
        }

        if (config.Scan.IsEnabled("frontend"))
        {
            // фронты ищутся от корня; где искать точнее — источники анализатора node
            foreach (var frontend in FrontendScanner.Scan(rootDir, Array.Empty<string>(), projects.Values))
            {
                projects[frontend.FullPath] = frontend;
                Report(EngineStage.Discover, $"фронтенд {frontend.RelativePath}");
            }
            var frontCount = projects.Values.Count(p => p.IsFrontend);
            if (frontCount > 0) diag.SourcesUsed["фронтенды (package.json)"] = frontCount;
        }

        // ---------------------------------------------------------------- analyze
        var cache = new FactsCache(outDir, config.ScanFingerprint(), enabled: !options.NoCache);
        var scanFinds = config.ScanFinds();
        var sectionFinds = scanFinds.Where(f => f.By == ResourceFind.Section).ToList();
        var scanner = new SourceScanner(new ScanOptions(
            config.Advanced.Events.PublishMethods.ToHashSet(StringComparer.Ordinal),
            config.Advanced.Events.HandlerMethods.ToHashSet(StringComparer.Ordinal),
            config.Advanced.HttpClientMethods.ToHashSet(StringComparer.Ordinal),
            resources.SelectMany(r => r.Match.Types).ToHashSet(StringComparer.Ordinal))
        {
            CodeMarkers = scanFinds.Where(f => f.By == ResourceFind.Code).Select(f => (f.Key, f.Value)).ToList(),
        });

        var scanned = projects.Values
            .Where(p => p.Kind is not (ProjectKind.Test or ProjectKind.AppHost))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        for (var i = 0; i < scanned.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var project = scanned[i];
            var hash = FactsCache.HashInputs(project, config);
            if (cache.TryRestore(project, hash))
            {
                Report(EngineStage.Analyze, $"{project.Name} (кэш)", i + 1, scanned.Count);
                continue;
            }

            Report(EngineStage.Analyze, project.Name, i + 1, scanned.Count);
            if (config.Scan.IsEnabled("code")) scanner.Scan(project);
            if (config.Scan.IsEnabled("config"))
                AppSettingsScanner.Scan(project, config.Scan.ConfigFiles, config.HttpConfigTemplates, sectionFinds);
            if (config.Scan.IsEnabled("gateways")) GatewayConfigScanner.Scan(project, config.Scan.ConfigFiles);
            if (config.Scan.IsEnabled("openapi"))
            {
                OpenApiScanner.ScanSpecs(project, config.Scan.OpenApi);
                OpenApiScanner.ScanClientConfigs(project, config.Advanced.ApiClientConfigs);
            }
            if (config.Scan.IsEnabled("frontend") && project.IsFrontend)
                FrontendEndpointScanner.Scan(project, config.Scan.Frontend.EndpointFiles);
            cache.Remember(project, hash);
        }

        // ---------------------------------------------------------------- resolve
        Report(EngineStage.Resolve, "события, связи, модель");
        if (config.Scan.IsEnabled("events"))
        {
            IntegrationEventResolver.Apply(scanned, config.Advanced.Events.BaseTypes);
            InProcessMessages.Apply(scanned); // команды и уведомления медиатора — не события между сервисами
        }
        foreach (var project in scanned)
        {
            project.Facts.RemoveAll(f =>
                (!config.Scan.IsEnabled("events") && f.Kind is FactKind.Publishes or FactKind.Consumes or FactKind.Requests)
                || (!config.Scan.IsEnabled("grpc") && f.Kind is FactKind.GrpcServer or FactKind.GrpcClient));
        }
        CountSources(scanned, diag);

        if (!options.Check) cache.Save();
        return new ScanResult
        {
            RootDir = rootDir,
            OutputDir = outDir,
            ConfigPath = configPath,
            Config = config,
            LandscapeName = landscapeName,
            Resources = resources,
            Diagnostics = diag,
            Projects = projects,
            Solutions = solutions,
            CacheHits = cache.Hits,
            CacheMisses = cache.Misses,
        };
    }

    /// <summary>emit: LikeC4, ручной файл, отчёт, снимок. Общая часть для v2 и для режима анализаторов.</summary>
    public static EngineResult Emit(AnalysisResult a, EngineOptions options, IProgress<EngineProgress>? progress = null)
    {
        void Report(EngineStage stage, string message, int current = 0, int total = 0) =>
            progress?.Report(new EngineProgress(stage, message, current, total));
        var (outDir, model, config, diag, projects, landscapeName) = (a.OutputDir, a.Model, a.Config, a.Diagnostics, a.Projects, a.LandscapeName);

        Report(EngineStage.Emit, outDir);
        // выключенные ресурсы — вместе со связями, до записи и до подсчёта переименований
        if (Orchestration.ResourceFilter.RemoveDisabled(model, config) is > 0 and var removed)
            Report(EngineStage.Emit, $"выключенные ресурсы: убрано элементов {removed}");
        var renamed = IdMigration.Changes(IdMigration.ReadPrevious(outDir), IdMigration.ReadCurrent(model));
        diag.RenamedElements.AddRange(renamed.Where(r => !r.Old.EndsWith("_db", StringComparison.Ordinal)));

        var generated = LikeC4Writer.Render(model, config, landscapeName).ToList();
        // тепловая карта качества — по счётчикам последнего анализа, для текущей модели
        if (Quality.QualityHeatmap.Load(outDir) is { } heatmap) generated.Add(Quality.QualityHeatmap.Render(model, model.Title, heatmap));
        string? snapshotId = null;
        var changes = LikeC4Writer.Sync(outDir, generated, dryRun: options.Check);

        if (!options.Check)
        {
            diag.RewrittenManualFiles.AddRange(IdMigration.RewriteManual(outDir, renamed));
            LikeC4Writer.EnsureManualFile(outDir, model);
            // в режиме анализаторов каталог API пишет сам анализатор dotnet: у оркестратора нет спек
            if (config.Advanced.ApiCatalog && !a.FromAnalyzers) ApiCatalogWriter.Write(outDir, projects.Values, model, diag);
            if (options.Snapshot && !a.FromAnalyzers) File.WriteAllText(Path.Combine(outDir, "c4gen.snapshot.json"), Output.Snapshot.Serialize(projects.Values));
            snapshotId = SnapshotStore.Save(outDir, SnapshotStore.Create(model, generated, config.Scan.Environment));
        }

        var result = new EngineResult
        {
            RootDir = a.RootDir,
            OutputDir = outDir,
            ConfigPath = a.ConfigPath,
            Config = config,
            Model = model,
            Diagnostics = diag,
            Projects = projects,
            Solutions = a.Solutions,
            Changes = changes,
            CacheHits = a.CacheHits,
            SnapshotId = snapshotId,
            CacheMisses = a.CacheMisses,
            ImportedFindings = a.ImportedFindings,
            Rules = a.Rules,
        };
        result.Registry = RegistryState.Compute(result);
        if (!options.Check)
            File.WriteAllText(Path.Combine(outDir, "c4gen-report.md"), ReportWriter.Render(model, diag, landscapeName, projects.Count, config.Scan.Environment));
        Report(EngineStage.Done, changes.Count == 0 ? "изменений нет" : $"изменено файлов: {changes.Count}");
        return result;
    }

    /// <summary>Папка модели без запуска анализа (для снимков и diff): -o → output из конфига → &lt;корень&gt;/docs/c4.</summary>
    public static string ResolveOutputDir(EngineOptions options)
    {
        var firstInput = Path.GetFullPath(options.Inputs[0]);
        var rootDir = Directory.Exists(firstInput) ? firstInput : Path.GetDirectoryName(firstInput)!;
        var (config, _) = LoadConfig(options.ConfigPath, rootDir);
        return Path.GetFullPath(options.OutputDir
                                ?? (config.Output is null ? null : Paths.Combine(config.BaseDirectory, config.Output))
                                ?? Path.Combine(rootDir, "docs", "c4"));
    }

    /// <summary>c4gen.json: явный путь → рядом с корнем → умолчания.</summary>
    public static (C4GenConfig Config, string? Path) LoadConfig(string? explicitPath, string rootDir)
    {
        var path = Path.GetFullPath(explicitPath ?? Path.Combine(rootDir, "c4gen.json"));
        if (!File.Exists(path))
        {
            if (explicitPath is not null) throw new C4GenException($"Конфиг не найден: {path}");
            return (C4GenConfig.Default(rootDir), null);
        }
        try
        {
            return (C4GenConfig.Load(path), path);
        }
        catch (JsonException ex)
        {
            // загрузка останавливается на первом месте; сколько их всего — проверка формата (0.7.29)
            var total = ConfigFormat.Check(File.ReadAllText(path), Path.GetDirectoryName(path)!).Problems.Count;
            var more = total > 1 ? $" Всего мест не в формате c4gen: {total} — список сразу: c4gen check-config." : "";
            throw new C4GenException($"Ошибка в {path}: {ex.Message}{more}");
        }
    }

    /// <summary>
    /// Входы .NET: явные .sln/.slnx/.csproj из аргументов → источники dotnet (sources[])
    /// (маски относительно c4gen.json) → все *.slnx (или *.sln) в папке → если солюшенов нет — *.csproj в папке и до трёх
    /// уровней вглубь (библиотека или сервис без солюшена). Пусто — .NET в этой папке нет.
    /// </summary>
    public static List<string> ResolveSolutions(IReadOnlyList<string> inputs, C4GenConfig config, string rootDir, List<string> warnings)
    {
        static bool IsSolution(string f) =>
            f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase);
        static bool IsInput(string f) => IsSolution(f) || IsProjectFile(f);

        var explicitFiles = inputs.Where(f => File.Exists(f) && IsInput(f)).Select(f => Path.GetFullPath(f)).ToList();
        if (explicitFiles.Count > 0) return explicitFiles;

        var result = new List<string>();
        var fromSources = config.SourcesOf(Orchestration.FragmentBridge.AnalyzerId).Select(s => s.Path).ToList();
        foreach (var pattern in fromSources.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            var found = Paths.ExpandGlob(config.BaseDirectory, pattern).Where(f => File.Exists(f) && IsInput(f)).ToList();
            if (found.Count == 0) warnings.Add($"источники dotnet: ничего не найдено по '{pattern}'");
            result.AddRange(found.Select(f => Path.GetFullPath(f)).Where(f => !result.Contains(f, StringComparer.OrdinalIgnoreCase)));
        }
        if (result.Count > 0) return result;

        var dirs = inputs.Select(i => Path.GetFullPath(i)).Where(d => Directory.Exists(d)).DefaultIfEmpty(rootDir).ToList();
        foreach (var dir in dirs)
        {
            var slnx = Directory.GetFiles(dir, "*.slnx").Order(StringComparer.OrdinalIgnoreCase).ToList();
            result.AddRange(slnx.Count > 0 ? slnx : Directory.GetFiles(dir, "*.sln").Order(StringComparer.OrdinalIgnoreCase).ToList());
        }
        if (result.Count > 0) return result;

        // солюшена нет: проекты в папке (библиотека, отдельный сервис)
        foreach (var dir in dirs) result.AddRange(FindProjects(dir, Orchestration.AnalyzerDiscovery.MaxDepth));
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsProjectFile(string path) =>
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> FindProjects(string dir, int depth)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.GetFiles(dir).Where(IsProjectFile).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var file in files) yield return Path.GetFullPath(file);
        if (depth <= 0) yield break;
        string[] subdirs;
        try
        {
            subdirs = Directory.GetDirectories(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var sub in subdirs.Order(StringComparer.OrdinalIgnoreCase)
                     .Where(d => !Orchestration.AnalyzerDiscovery.SkipDirs.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('.')))
        foreach (var file in FindProjects(sub, depth - 1))
            yield return file;
    }

    private static void CountSources(List<ProjectInfo> scanned, Diagnostics diag)
    {
        void Count(string name, int value)
        {
            if (value > 0) diag.SourcesUsed[name] = value;
        }

        Count("C#-файлы", scanned.Sum(p => p.SourceFiles.Count));
        Count("конфиги (appsettings и др.)", scanned.SelectMany(p => p.Facts)
            .Where(f => f.Kind is FactKind.Section or FactKind.Url or FactKind.TokenClient
                        || (f.Kind == FactKind.HttpClient && f.Detail is { } detail
                            && (detail.StartsWith("template:", StringComparison.Ordinal) || detail.StartsWith(AppSettingsScanner.GrpcOrigin + ":", StringComparison.Ordinal))))
            .Select(f => f.File).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Count("маршруты шлюзов", scanned.Sum(p => p.GatewayRoutes.Count));
        Count("OpenAPI-спеки", scanned.Sum(p => p.OpenApiDocs.Count));
        Count("ссылки клиентов на спеки", scanned.Sum(p => p.ApiReferences.Count));
        Count("файлы каталога endpoints", scanned.SelectMany(p => p.Facts).Where(f => f.Kind == FactKind.FrontendCall)
            .Select(f => f.File).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Count("интеграционные события", scanned.SelectMany(p => p.Facts).Where(f => f.Kind is FactKind.Publishes or FactKind.Consumes)
            .Select(f => f.Value).Distinct(StringComparer.Ordinal).Count());
    }
}
