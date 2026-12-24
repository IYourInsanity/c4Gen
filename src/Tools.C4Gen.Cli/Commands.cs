using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Diagnose;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Output;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Quality;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Cli;

internal static partial class Commands
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<int> RunAsync(CliOptions options)
    {
        using var cts = new CancellationTokenSource();
        if (options.Command != Command.Worker)
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
        }

        try
        {
            return options.Command switch
            {
                Command.Schema => Schema(options),
                Command.Init => Init(options, cts.Token),
                Command.Scaffold => Scaffold(options, cts.Token),
                Command.Diff => Diff(options),
                Command.Template when options.Argument == "new" => TemplateNew(options, cts.Token),
                Command.Template => TemplateCheck(options, cts.Token),
                Command.Analyze when options.ListRules => ListQualityRules(options),
                Command.Analyze or Command.CodeAnalysis => Analyze(options, cts.Token),
                Command.ValidateFragment => ValidateFragments(options),
                Command.Link => Link(options),
                Command.Analyzers => Analyzers(options),
                Command.Trust => Trust(options),
                Command.Untrust => Untrust(options),
                Command.Explain => Explain(options, cts.Token),
                Command.Diagnose => Diagnose(options, cts.Token),
                Command.Decode => Decode(options),
                Command.Rules => RulesCommand(options, cts.Token),
                Command.Elements => Elements(options, cts.Token),
                Command.CheckConfig => CheckConfig(options),
                Command.Worker => await Worker.RunAsync(),
                _ => Generate(options, cts.Token),
            };
        }
        catch (C4GenException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Отменено.");
            return 130;
        }
    }

    private static EngineOptions EngineOptionsOf(CliOptions o, bool check) => new()
    {
        Inputs = o.Inputs,
        ConfigPath = o.ConfigPath,
        EnvironmentOverride = o.EnvironmentOverride,
        OutputDir = o.OutputDir,
        Check = check,
        NoCache = o.NoCache,
        Snapshot = o.Snapshot,
        Analyzers = o.Analyzers,
    };

    private static IProgress<EngineProgress> ConsoleProgress(bool verbose) => new SyncProgress(p =>
    {
        switch (p.Stage)
        {
            case EngineStage.Discover when verbose || !p.Message.Contains('(') :
                Console.WriteLine($"  {p.Message}");
                break;
            case EngineStage.Analyze when verbose:
                Console.WriteLine($"  [{p.Current}/{p.Total}] {p.Message}");
                break;
            case EngineStage.Resolve or EngineStage.Emit:
                Console.WriteLine($"{p.Stage}: {p.Message}");
                break;
        }
    });

    private static int Generate(CliOptions options, CancellationToken ct)
    {
        var check = options.Command == Command.Check;
        var result = C4GenEngine.Run(EngineOptionsOf(options, check), ConsoleProgress(options.Verbose), ct);

        Console.WriteLine($"Корень:    {result.RootDir}");
        Console.WriteLine($"Окружение: {result.Config.Scan.Environment ?? "без приоритета"}");
        Console.WriteLine($"Конфиг:    {result.ConfigPath ?? "(нет — умолчания; c4gen init создаст)"}");
        Console.WriteLine($"Кэш:       {result.CacheHits} из кэша, {result.CacheMisses} разобрано");
        if (result.Diagnostics.SourcesUsed.Count > 0)
            Console.WriteLine($"Источники: {string.Join(", ", result.Diagnostics.SourcesUsed.Select(s => $"{s.Key} {s.Value}"))}");

        if (check)
        {
            if (result.UpToDate)
            {
                Console.WriteLine("LikeC4-модель актуальна.");
                return 0;
            }
            Console.Error.WriteLine("LikeC4-модель устарела, нужно перегенерировать:");
            foreach (var file in result.Changes) Console.Error.WriteLine($"  {file}");
            return 3;
        }

        if (result.Diagnostics.RewrittenManualFiles.Count > 0)
            Console.WriteLine($"manual/:   ссылки на переименованные элементы исправлены в {result.Diagnostics.RewrittenManualFiles.Count} файлах");
        Console.WriteLine($"Вывод:     {result.OutputDir}");
        Console.WriteLine(result.UpToDate ? "Изменений в модели нет." : $"Изменено файлов: {result.Changes.Count}");
        if (options.Verbose) foreach (var change in result.Changes) Console.WriteLine($"  {change}");
        ReportWriter.PrintSummary(result.Model, result.Diagnostics);
        return 0;
    }

    private static int Explain(CliOptions options, CancellationToken ct)
    {
        var result = C4GenEngine.Run(EngineOptionsOf(options, check: true), null, ct);
        Console.Write(Explainer.Explain(result, options.Argument!));
        return 0;
    }

    private static int Schema(CliOptions options)
    {
        var schema = ConfigSchema.Generate();
        if (options.OutputDir is null)
        {
            Console.WriteLine(schema);
            return 0;
        }
        File.WriteAllText(Path.GetFullPath(options.OutputDir), schema, new UTF8Encoding(false));
        Console.WriteLine($"Схема записана: {Path.GetFullPath(options.OutputDir)}");
        return 0;
    }

    /// <summary>Разница между снимками модели: по умолчанию база → последний (или предыдущий → последний, если база и есть последний).</summary>
    private static int Diff(CliOptions options)
    {
        var outDir = C4GenEngine.ResolveOutputDir(EngineOptionsOf(options with { OutputDir = null }, check: true));
        var snapshots = SnapshotStore.List(outDir);
        if (snapshots.Count == 0) throw new C4GenException($"Снимков нет в {outDir}: запустите генерацию хотя бы раз.");

        var to = options.To ?? snapshots[0].Id;
        var from = (options.From ?? "base") switch
        {
            "base" => SnapshotStore.GetBase(outDir) is { } b && b != to ? b : snapshots.Skip(1).FirstOrDefault()?.Id,
            "prev" => snapshots.SkipWhile(s => s.Id != to).Skip(1).FirstOrDefault()?.Id,
            var id => id,
        };
        if (from is null) throw new C4GenException("Сравнивать не с чем: есть только один снимок.");

        var old = SnapshotStore.Load(outDir, from) ?? throw new C4GenException($"Снимок не найден: {from}");
        var current = SnapshotStore.Load(outDir, to) ?? throw new C4GenException($"Снимок не найден: {to}");
        var markdown = ModelDiff.ToMarkdown(ModelDiff.Compare(old, current));
        if (options.OutputDir is { } file)
        {
            File.WriteAllText(Path.GetFullPath(file), markdown, new UTF8Encoding(false));
            Console.WriteLine($"Записано: {Path.GetFullPath(file)}");
        }
        else Console.Write(markdown);
        return 0;
    }

    /// <summary>
    /// Анализ качества: модель строится без записи (как check), затем правила и пакеты.
    /// -o — файл отчёта (.sarif → SARIF, иначе Markdown), а не папка модели.
    /// </summary>
    private static int Analyze(CliOptions options, CancellationToken ct)
    {
        var result = C4GenEngine.Run(EngineOptionsOf(options with { OutputDir = null }, check: true), ConsoleProgress(options.Verbose), ct);
        var code = options.Code || options.Command == Command.CodeAnalysis;
        var report = QualityAnalyzer.Run(result, new QualityOptions
        {
            // c4gen sonar — только код (пакеты — c4gen analyze); analyze --code — и то и другое
            AuditPackages = options.NoPackages || options.Command == Command.CodeAnalysis ? false : null,
            CodeAnalysis = code,
            Progress = m => Console.WriteLine($"Quality: {m}"),
        }, ct);

        // тепловая карта на схеме: счётчики — в .c4gen папки модели, view — _quality/heatmap.c4 (если модель уже сгенерирована)
        if (Directory.Exists(result.OutputDir)) QualityHeatmap.Save(result.OutputDir, result.Model, result.Model.Title, report);

        return WriteQualityReport(options, result.OutputDir, report, code);
    }

    private static int WriteQualityReport(CliOptions options, string outputDir, QualityReport report, bool code)
    {
        Console.WriteLine();
        foreach (var f in report.Findings)
        {
            var mark = f.Severity switch { Severity.Error => "ERR ", Severity.Warning => "WARN", _ => "INFO" };
            var where = f.File is null ? "" : $"  [{f.File}{(f.Line > 0 ? ":" + f.Line : "")}]";
            Console.WriteLine($"{mark} {f.RuleId} {(report.HasBaseline && f.IsNew ? "(new) " : "")}{f.Message}{where}");
        }
        foreach (var note in report.Notes.Distinct()) Console.WriteLine($"NOTE {note}");
        Console.WriteLine();
        if (code && report.CodeAnalysis is { } run)
        {
            var failed = run.Targets.Count(t => !t.Succeeded);
            Console.WriteLine($"Проверка кода: {string.Join(", ", run.Analyzers)}; собрано {run.Targets.Count - failed} из {run.Targets.Count}, " +
                              $"отчётов {run.Reports}, находок {report.Findings.Count(f => f.Source == CodeAnalysis.SourceName)}, " +
                              $"{(run.FinishedAt - run.StartedAt).TotalMinutes:0.#} мин.");
        }
        Console.WriteLine(report.HasBaseline
            ? $"Находок: {report.Findings.Count}, новых: {report.New}, исправлено с базы: {report.Fixed}."
            : $"Находок: {report.Findings.Count}. Базовой линии нет — все находки считаются новыми (принять текущие: c4gen analyze --accept).");

        if (options.OutputDir is { } file)
        {
            var path = Path.GetFullPath(file);
            var text = path.EndsWith(".sarif", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".sarif.json", StringComparison.OrdinalIgnoreCase)
                ? QualityOutput.ToSarif(report)
                : QualityOutput.ToMarkdown(report);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            Console.WriteLine($"Записано: {path}");
        }

        if (options.Accept)
        {
            var baseline = QualityBaseline.Save(outputDir, report);
            Console.WriteLine($"Базовая линия: {baseline.Entries.Count} находок → {QualityBaseline.PathOf(outputDir)} (стоит закоммитить).");
            return 0;
        }

        var min = Enum.Parse<Severity>(options.MinSeverity, ignoreCase: true);
        var fails = options.FailOn switch
        {
            "none" => false,
            "any" => report.Fails(min, onlyNew: false),
            _ => report.Fails(min, onlyNew: true),
        };
        return fails ? 4 : 0;
    }

    // ================================================================== протокол анализаторов

    /// <summary>Файлы-аргументы: c4gen-analyzer.json (и *.c4gen-analyzer.json) — манифесты, остальное — фрагменты.</summary>
    private static (List<(string Path, Fragment Fragment)> Fragments, List<AnalyzerManifest> Manifests, bool Ok) ReadProtocolFiles(CliOptions options)
    {
        var fragments = new List<(string, Fragment)>();
        var manifests = new List<AnalyzerManifest>();
        var ok = true;
        foreach (var path in options.Inputs)
        {
            try
            {
                if (Path.GetFileName(path).EndsWith(AnalyzerManifest.FileName, StringComparison.OrdinalIgnoreCase))
                    manifests.Add(ProtocolJson.ReadManifestFile(path));
                else
                    fragments.Add((path, ProtocolJson.ReadFragmentFile(path)));
            }
            catch (ProtocolException ex)
            {
                Console.Error.WriteLine(ex.Message);
                ok = false;
            }
        }
        if (fragments.Count == 0) Console.Error.WriteLine("Укажите хотя бы один фрагмент (.json).");
        return (fragments, manifests, ok && fragments.Count > 0);
    }

    /// <summary>Проверка фрагментов (и манифестов): код 1 — есть ошибки.</summary>
    private static int ValidateFragments(CliOptions options)
    {
        var (fragments, manifests, ok) = ReadProtocolFiles(options);
        var errors = 0;
        foreach (var manifest in manifests)
        {
            var issues = FragmentValidator.Validate(manifest);
            Console.WriteLine($"{manifest.Id} (манифест): {(issues.Count == 0 ? "ок" : "")}");
            foreach (var issue in issues) Console.WriteLine("  " + issue);
            errors += issues.Count(i => i.IsError);
        }
        foreach (var (path, fragment) in fragments)
        {
            var manifest = manifests.FirstOrDefault(m => m.Id == fragment.Analyzer.Id);
            var issues = FragmentValidator.Validate(fragment, manifest);
            Console.WriteLine($"{Path.GetFileName(path)} ({fragment.Analyzer.Id} {fragment.Analyzer.Version}{(manifest is null ? ", без манифеста" : "")}): " +
                              $"единиц {fragment.Units.Count}, элементов {fragment.Elements.Count}, связей {fragment.Relations.Count}, " +
                              $"предоставляет {fragment.Provides.Count}, требует {fragment.Requires.Count}, находок {fragment.Findings.Count}");
            foreach (var issue in issues) Console.WriteLine("  " + issue);
            errors += issues.Count(i => i.IsError);
        }
        return ok && errors == 0 ? 0 : 1;
    }

    /// <summary>Сопоставление контрактов из файлов — какие связи между фрагментами построит оркестратор.</summary>
    /// <summary>c4gen analyzers [папка] — экосистемы папки: найдено ли, участвует ли, почему.</summary>
    /// <summary>c4gen diagnose: подозрительные места модели — обезличенный отчёт для доработки генератора.</summary>
    private static int Diagnose(CliOptions options, CancellationToken ct)
    {
        var result = C4GenEngine.Run(EngineOptionsOf(options with { OutputDir = null }, check: true), ConsoleProgress(options.Verbose), ct);
        var report = DiagnosticReport.Create(result);

        Console.WriteLine();
        foreach (var group in report.Suspects.GroupBy(s => s.Code).OrderBy(g => g.Key, StringComparer.Ordinal))
            Console.WriteLine($"{group.Key} {group.First().Title}: {group.Count()}");
        Console.WriteLine();
        Console.WriteLine($"Подозрений: {report.Suspects.Count} (высоких {report.Suspects.Count(s => s.Level == SuspectLevel.High)}), " +
                          $"псевдонимов: {report.Pseudonyms}" + (report.Redacted > 0 ? $", дочищено последним проходом: {report.Redacted}" : "") + ".");
        Console.WriteLine($"Посмотреть перед отправкой: {report.PreviewDir}");
        Console.WriteLine($"Расшифровка (не отправлять): {report.MappingPath}");
        if (report.ZipPath is { } zip)
        {
            Console.WriteLine($"Отправить: {zip}");
            return 0;
        }

        // сюда попадать не должно: дочистка заменяет всё найденное; если нет — архив не создаётся
        Console.Error.WriteLine("Архив не создан: в отчёте остались исходные имена (видны только вам):");
        foreach (var leak in report.Leaks.Take(20)) Console.Error.WriteLine("  " + leak);
        return 5;
    }

    /// <summary>c4gen rules test | facts | new | init | api — правила проекта на Lua.</summary>
    private static int RulesCommand(CliOptions options, CancellationToken ct)
    {
        switch (options.Argument?.ToLowerInvariant())
        {
            case "test":
                return options.Watch ? RulesWatch(options, ct) : RulesTest(options, ct);
            case "facts":
                return RulesFacts(options, ct);
            case "new":
                return RulesNew(options);
            case "init":
                return RulesInit(options);
            case "api":
                // c4gen rules api — таблицы; c4gen rules api <функция> — описание и пример одной функции
                if (options.Name is { Length: > 0 } fn)
                {
                    var found = Tools.C4Gen.Rules.RulesApi.Functions.Where(f => f.Name.Equals(fn, StringComparison.OrdinalIgnoreCase)
                                                                              || Tools.C4Gen.Rules.RulesApi.KeyOf(f).Equals(fn, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (found.Count == 0)
                    {
                        Console.Error.WriteLine($"rules api: функции «{fn}» нет. Список: c4gen rules api.");
                        return 1;
                    }
                    foreach (var f in found)
                        Console.WriteLine($"{Tools.C4Gen.Rules.RulesApi.KeyOf(f)}({string.Join(", ", f.Params.Select(p => p.Name))})\n{f.Doc}\n\n{Tools.C4Gen.Rules.RulesApi.ExampleOf(f)}\n");
                    return 0;
                }
                Console.Write(Tools.C4Gen.Rules.RulesApi.Markdown());
                Console.WriteLine("\nПримеры: c4gen rules api <функция> (например, c4gen rules api link) или docs/rules/functions.md.");
                return 0;
            default:
                Console.Error.WriteLine($"rules: неизвестная подкоманда «{options.Argument}». Есть: test, facts, new, init, api.");
                return 1;
        }
    }

    /// <summary>Конфиг профиля и папка, от которой считаются rules.files.</summary>
    private static (C4GenConfig Config, string BaseDir) RulesConfigOf(CliOptions options)
    {
        var root = C4GenEngine.RootOf(new EngineOptions { Inputs = options.Inputs });
        var (config, path) = C4GenEngine.LoadConfig(options.ConfigPath, root);
        return (config, path is null ? root : Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    private static int RulesTest(CliOptions options, CancellationToken ct)
    {
        Tools.C4Gen.Rules.RulesRun? run = null;
        var engine = EngineOptionsOf(options, check: true) with { RulesReport = r => run = r, RulesOnly = options.Only };
        C4GenEngine.Run(engine, options.Verbose ? ConsoleProgress(true) : null, ct);
        if (run is null)
        {
            Console.WriteLine("Правила не выполнялись: rules.enabled = false или режим --analyzers=legacy.");
            return 0;
        }
        Console.Write(run.Render());
        return run.HasErrors ? 1 : 0;
    }

    /// <summary>rules test --watch: сохранили правило — прогон заново (факты — из кэша, поэтому быстро).</summary>
    private static int RulesWatch(CliOptions options, CancellationToken ct)
    {
        var (config, baseDir) = RulesConfigOf(options);
        var dirs = Tools.C4Gen.Rules.RuleRunner.WatchDirs(config.Rules, baseDir).Where(Directory.Exists).ToList();
        if (dirs.Count == 0)
        {
            Console.Error.WriteLine("rules test --watch: папки правил нет — c4gen rules init.");
            return 1;
        }
        var changed = new SemaphoreSlim(0);
        var watchers = dirs.Select(dir =>
        {
            var w = new FileSystemWatcher(dir, "*.lua") { IncludeSubdirectories = true, EnableRaisingEvents = true };
            w.Changed += (_, _) => changed.Release();
            w.Created += (_, _) => changed.Release();
            w.Renamed += (_, _) => changed.Release();
            w.Deleted += (_, _) => changed.Release();
            return w;
        }).ToList();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] прогон правил…");
                try
                {
                    RulesTest(options, ct);
                }
                catch (C4GenException ex)
                {
                    Console.Error.WriteLine(ex.Message);
                }
                Console.WriteLine($"Жду изменений в {string.Join(", ", dirs)} (Ctrl+C — выход)");
                changed.Wait(ct);
                // редактор пишет файл несколькими событиями — подождать, пока утихнет
                while (changed.Wait(300, ct)) { }
                Console.WriteLine();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            foreach (var w in watchers) w.Dispose();
        }
        return 0;
    }

    /// <summary>rules facts [вид] [--where …] [--limit N]: то же, что show() в правиле, без файла.</summary>
    private static int RulesFacts(CliOptions options, CancellationToken ct)
    {
        Tools.C4Gen.Rules.RulesRun? run = null;
        var query = Tools.C4Gen.Rules.RuleRunner.FactsQuery(options.Name, options.Where, options.Limit);
        var engine = EngineOptionsOf(options, check: true) with { RulesReport = r => run = r, RulesInline = query };
        C4GenEngine.Run(engine, options.Verbose ? ConsoleProgress(true) : null, ct);
        var file = run?.Files.FirstOrDefault();
        if (file is null) return 0;
        if (file.Error is not null)
        {
            Console.Error.WriteLine(file.Error.Replace("rules-facts:1: ", "", StringComparison.Ordinal));
            return 1;
        }
        foreach (var o in file.Output) Console.WriteLine(o.Text);
        if (options.Name is null) Console.WriteLine("\nВид → c4gen rules facts <вид> (grpc.client или grpc_client).");
        return 0;
    }

    private static int RulesNew(CliOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Name))
        {
            Console.Error.WriteLine("rules new: укажите имя правила: c4gen rules new grpc [--from grpc].");
            return 1;
        }
        var (config, baseDir) = RulesConfigOf(options);
        var dir = Tools.C4Gen.Rules.RuleRunner.RulesDir(config.Rules, baseDir);
        var name = options.Name.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) ? options.Name[..^4] : options.Name;
        var path = Path.Combine(dir, name + ".lua");
        if (File.Exists(path))
        {
            Console.Error.WriteLine($"rules new: {path} уже есть.");
            return 1;
        }
        Directory.CreateDirectory(dir);
        File.WriteAllText(path, Tools.C4Gen.Rules.RuleRunner.Template(options.From, name), new UTF8Encoding(false));
        Console.WriteLine($"Создано: {path}");
        if (!File.Exists(Path.Combine(dir, "c4gen.d.lua"))) Console.WriteLine("Подсказки в редакторе: c4gen rules init.");
        Console.WriteLine($"Проверка: c4gen rules test --watch --only {name}");
        return 0;
    }

    private static int RulesInit(CliOptions options)
    {
        var (config, baseDir) = RulesConfigOf(options);
        var dir = Tools.C4Gen.Rules.RuleRunner.RulesDir(config.Rules, baseDir);
        Directory.CreateDirectory(dir);
        foreach (var (file, text, overwrite) in Tools.C4Gen.Rules.RuleScaffold.Files())
        {
            var path = Path.Combine(dir, file);
            if (File.Exists(path) && !overwrite)
            {
                Console.WriteLine($"Есть: {path}");
                continue;
            }
            File.WriteAllText(path, text, new UTF8Encoding(false));
            Console.WriteLine($"{(overwrite ? "Обновлено" : "Создано")}: {path}");
        }
        Console.WriteLine("Дальше: c4gen rules facts — какие факты есть; c4gen rules new <имя> --from grpc — правило из заготовки.");
        return 0;
    }

    /// <summary>c4gen decode "W07Gateway → w12_db" — расшифровать псевдонимы по таблице профиля.</summary>
    private static int Decode(CliOptions options)
    {
        var outDir = C4GenEngine.ResolveOutputDir(EngineOptionsOf(options with { OutputDir = null }, check: true));
        var root = Directory.Exists(options.Inputs[0]) ? options.Inputs[0] : Path.GetDirectoryName(options.Inputs[0])!;
        if (!File.Exists(Path.Combine(DiagnosticReport.DirOf(outDir), DiagnosticReport.MappingFile)))
        {
            Console.Error.WriteLine($"Таблицы псевдонимов нет ({DiagnosticReport.DirOf(outDir)}): сначала c4gen diagnose.");
            return 1;
        }
        Console.WriteLine(DiagnosticReport.Decode(outDir, root, options.Argument ?? ""));
        return 0;
    }

    private static int Analyzers(CliOptions options)
    {
        var root = Directory.Exists(options.Inputs[0]) ? options.Inputs[0] : Path.GetDirectoryName(options.Inputs[0])!;
        var (config, _) = C4GenEngine.LoadConfig(options.ConfigPath, root);
        var found = AnalyzerDiscovery.Detect(root, config, options.Inputs);
        foreach (var a in found)
        {
            var trust = a.Manifest is { } m && !a.IsDotnet && a.Settings?.Fragment is not { Length: > 0 }
                ? AnalyzerTrust.IsTrusted(m) ? "" : "  ⚠ не доверен (c4gen trust " + a.Id + ")"
                : "";
            Console.WriteLine($"{(a.Enabled ? "✓" : "·")} {a.Name,-22} {a.Id,-10} {a.Reason}{trust}");
        }
        if (found.All(a => !a.Enabled)) Console.WriteLine(AnalyzerDiscovery.NothingFound(root, found));
        return 0;
    }

    /// <summary>c4gen trust [id | путь к c4gen-analyzer.json].</summary>
    private static int Trust(CliOptions options)
    {
        var installed = AnalyzerDiscovery.Installed();
        if (options.Argument is null)
        {
            foreach (var m in installed)
                Console.WriteLine($"{(AnalyzerTrust.IsBundled(m) ? "поставка " : AnalyzerTrust.IsTrusted(m) ? "доверен  " : "не доверен")}  {m.Id,-10} {m.Directory}");
            return 0;
        }
        var manifest = File.Exists(options.Argument)
            ? ProtocolJson.ReadManifestFile(Path.GetFullPath(options.Argument))
            : installed.FirstOrDefault(m => string.Equals(m.Id, options.Argument, StringComparison.OrdinalIgnoreCase))
              ?? throw new C4GenException($"Анализатор {options.Argument} не найден: ни файла манифеста, ни установленного с таким id.");
        if (AnalyzerTrust.IsBundled(manifest))
        {
            Console.WriteLine($"{manifest.Id} — из поставки c4gen, доверие не нужно.");
            return 0;
        }
        Console.WriteLine($"Анализатор {manifest.Name} ({manifest.Id}), {manifest.Directory}");
        Console.WriteLine($"Команда: {string.Join(' ', manifest.Command)}");
        var entry = AnalyzerTrust.Trust(manifest);
        Console.WriteLine($"Доверие записано ({entry.Hash[..19]}…). Изменится манифест или исполняемый файл — понадобится снова.");
        return 0;
    }

    private static int Untrust(CliOptions options)
    {
        if (options.Argument is null) throw new C4GenException("untrust: укажите id анализатора.");
        Console.WriteLine(AnalyzerTrust.Revoke(options.Argument) ? $"Доверие к {options.Argument} отозвано." : $"{options.Argument} не было в доверенных.");
        return 0;
    }

    private static int Link(CliOptions options)
    {
        var (fragments, manifests, ok) = ReadProtocolFiles(options);
        if (!ok) return 1;
        var result = ContractMatcher.Match(fragments.Select(f => f.Fragment).ToList(), manifests);
        var titles = fragments.SelectMany(f => f.Fragment.Elements).GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First().Title);
        string Name(string id) => titles.TryGetValue(id, out var title) ? $"{title} ({id})" : id;

        var sb = new StringBuilder();
        sb.Append("# Связи по контрактам\n\n| Откуда | Куда | Вид | Что | Через |\n|---|---|---|---|---|\n");
        foreach (var link in result.Merged())
        {
            var mark = link.Ambiguous ? " ⚠ неоднозначно" : link.Inferred ? " (догадка)" : "";
            sb.Append($"| {Name(link.From)} | {Name(link.To)} | {link.Relation}{mark} | {link.Title} | {(link.Via is null ? "" : Name(link.Via))} |\n");
        }
        if (result.Unmatched.Count > 0)
        {
            sb.Append("\n## Требования без пары\n\n");
            foreach (var u in result.Unmatched)
                sb.Append($"- {Name(u.Require.Element)}: `{u.Require.Contract}`" +
                          (u.Candidates.Count > 0 ? $" — кандидаты: {string.Join(", ", u.Candidates.Select(c => Name(c)))}" : "") + "\n");
        }
        if (result.Unused.Count > 0)
        {
            sb.Append("\n## Предоставлено, но никому не нужно\n\n");
            foreach (var u in result.Unused) sb.Append($"- {Name(u.Provide.Element)}: `{u.Provide.Contract}`\n");
        }

        var text = sb.ToString();
        if (options.OutputDir is { } file)
        {
            File.WriteAllText(Path.GetFullPath(file), text, new UTF8Encoding(false));
            Console.WriteLine($"Записано: {Path.GetFullPath(file)}");
        }
        else Console.Write(text);
        return 0;
    }

    /// <summary>Точечно записать не вышло — c4gen.json записан целиком (рядом .bak): сказать об этом.</summary>
    private static void PrintWhole(ConfigWriteResult written)
    {
        if (written.Whole) Console.WriteLine(ConfigFile.WholeNote(written) + " Прежний файл — c4gen.json.bak.");
    }

    /// <summary>init = scaffold в новый c4gen.json (если его ещё нет) + схема.</summary>
    private static int Init(CliOptions options, CancellationToken ct)
    {
        var root = Directory.Exists(options.Inputs[0]) ? options.Inputs[0] : Path.GetDirectoryName(options.Inputs[0])!;
        var configPath = Path.GetFullPath(options.ConfigPath ?? Path.Combine(root, "c4gen.json"));
        if (File.Exists(configPath))
        {
            Console.WriteLine($"{configPath} уже существует. Дополнить найденным: c4gen scaffold --write");
            return 0;
        }
        return Scaffold(options with { Write = true }, ct);
    }

    /// <summary>
    /// Обратная генерация конфига. Прогон без записи модели → предложение (закреплённые id, hosts для догадок,
    /// внешние системы) → c4gen.proposed.json или слияние с c4gen.json (ничего заданного не перезаписывается).
    /// </summary>
    private static int Scaffold(CliOptions options, CancellationToken ct)
    {
        var result = C4GenEngine.Run(EngineOptionsOf(options, check: true), ConsoleProgress(options.Verbose), ct);
        var proposal = ConfigScaffolder.Propose(result);
        var configPath = result.ConfigPath ?? Path.GetFullPath(options.ConfigPath ?? Path.Combine(result.RootDir, "c4gen.json"));
        var dir = Path.GetDirectoryName(configPath)!;
        File.WriteAllText(Path.Combine(dir, "c4gen.schema.json"), ConfigSchema.Generate(), new UTF8Encoding(false));

        var changes = new List<string>();
        string target;
        if (options.Write)
        {
            C4GenConfig merged;
            if (result.ConfigPath is null)
            {
                merged = proposal.Config;
                changes.Add("новый конфиг");
            }
            else
            {
                File.Copy(configPath, configPath + ".bak", overwrite: true);
                merged = ConfigScaffolder.Merge(result.Config, proposal.Config, changes);
            }
            target = configPath;
            // точечно (0.7.9): в c4gen.json меняются только добавленные ключи, комментарии остаются; рядом — .bak
            if (changes.Count > 0) PrintWhole(ConfigFile.Write(target, merged, wholeOnFailure: true));
        }
        else
        {
            target = Path.Combine(dir, "c4gen.proposed.json");
            var merged = result.ConfigPath is null
                ? proposal.Config
                : ConfigScaffolder.Merge(C4GenConfig.Load(configPath), proposal.Config, changes);
            // от текста c4gen.json: разница с ним — только предложенные строки
            var render = ConfigFile.Render(result.ConfigPath is null ? null : File.ReadAllText(configPath), merged);
            File.WriteAllText(target, render.Ok ? render.Text : merged.SerializeMinimal(), new UTF8Encoding(false));
        }

        Console.WriteLine(changes.Count == 0 && options.Write ? "Конфиг уже содержит всё найденное." : $"Записано: {target}");
        foreach (var change in changes) Console.WriteLine($"  + {change}");
        if (proposal.Notes.Count > 0)
        {
            Console.WriteLine("\nСтоит проверить руками:");
            foreach (var note in proposal.Notes) Console.WriteLine($"- {note}");
        }
        if (!options.Write) Console.WriteLine("\nПосмотрите разницу с c4gen.json и примените: c4gen scaffold --write");
        return 0;
    }

    /// <summary>
    /// Реестр «Элементы» против модели: статусы записей и новые элементы. Модель не пишется (прогон проверки), состояние —
    /// в &lt;out&gt;/.c4gen/registry-state.json. --apply дописывает новые в c4gen.json (библиотеки — с --all), заданное не меняется.
    /// </summary>
    private static int Elements(CliOptions options, CancellationToken ct)
    {
        var result = C4GenEngine.Run(EngineOptionsOf(options, check: true), ConsoleProgress(options.Verbose), ct);
        var state = result.Registry ?? RegistryState.Compute(result);
        RegistryState.Save(result.OutputDir, state);
        ConfigKeysState.Save(result.OutputDir, ConfigKeysState.Compute(result.Projects.Values));

        if (!options.NewOnly)
        {
            var found = state.Entries.Count(e => e.Status == RegistryEntryState.Found);
            var disabled = state.Entries.Count(e => e.Status == RegistryEntryState.Disabled);
            Console.WriteLine($"Реестр «Элементы»: записей {state.Entries.Count} — найдено {found}, не найдено {state.MissingCount}, выключено {disabled}.");
            foreach (var entry in state.Entries.Where(e => e.Hits is { Count: > 0 }))
            {
                var methods = result.Config.Elements[entry.Index].Find;
                Console.WriteLine($"  elements[{entry.Label}]");
                foreach (var hit in entry.Hits!)
                {
                    var find = methods.First(f => f.Key == hit.Key && f.Deep == hit.Deep);
                    var text = hit.Count == 0 ? "ничего не нашло" : $"мест: {hit.Count} · {hit.Where}";
                    Console.WriteLine($"    {RegistryRows.ForReport(find)} — {text}");
                }
            }
            foreach (var entry in state.Entries.Where(e => e.Status == RegistryEntryState.Missing))
                Console.WriteLine($"  не найден в последней генерации: elements[{entry.Label}]{(entry.Type is null ? "" : $" ({entry.Type})")}");
        }

        if (state.New.Count == 0)
        {
            Console.WriteLine("Новых элементов нет: всё, что нашла генерация, есть в реестре.");
            return 0;
        }
        Console.WriteLine($"Найдено новых: {state.New.Count} ([x] — добавить по умолчанию; библиотеки — с --all)");
        foreach (var candidate in state.New)
        {
            var e = candidate.Entry;
            var finds = string.Join(", ", e.Find.Select(f => f.Title));
            Console.WriteLine($"  [{(candidate.Suggested ? "x" : " ")}] {e.Type,-9} {e.Id,-24} {(e.Title is null ? "" : $"«{e.Title}»")}{(finds.Length > 0 ? "  " + finds : "")}");
            foreach (var note in candidate.Notes) Console.WriteLine($"        ! {note}");
        }
        if (!options.Apply)
        {
            Console.WriteLine("\nДобавить в c4gen.json: c4gen elements --apply (с библиотеками: --apply --all)");
            return 0;
        }

        var configPath = result.ConfigPath ?? Path.GetFullPath(options.ConfigPath ?? Path.Combine(result.RootDir, "c4gen.json"));
        C4GenConfig config;
        if (File.Exists(configPath))
        {
            File.Copy(configPath, configPath + ".bak", overwrite: true);
            config = C4GenConfig.Load(configPath);
        }
        else config = new C4GenConfig { Schema = "./c4gen.schema.json", BaseDirectory = Path.GetDirectoryName(configPath)! };
        var changes = new List<string>();
        var added = RegistryState.Apply(config, state.New.Where(c => c.Suggested || options.All).Select(c => c.Entry), changes);
        if (added == 0)
        {
            Console.WriteLine("Добавлять нечего.");
            return 0;
        }
        PrintWhole(ConfigFile.Write(configPath, config, wholeOnFailure: true));
        Console.WriteLine($"\nЗаписано: {configPath}");
        foreach (var change in changes) Console.WriteLine($"  + {change}");
        return 0;
    }

    /// <summary>
    /// Формат c4gen.json — все места сразу (0.7.29): путь, строка, что не так, подсказка, «было → станет»; затем отдельным списком
    /// ссылки (0.7.7): ошибки и предупреждения, тот же список, что в Desktop. Файл не меняется: заменяет только Desktop после
    /// подтверждения. Код 1 — есть места не в формате или ошибки ссылок (предупреждения код не меняют).
    /// </summary>
    private static int CheckConfig(CliOptions options)
    {
        var input = options.Inputs[0];
        var explicitPath = options.ConfigPath
                           ?? (File.Exists(input) && input.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? input : null);
        var root = Directory.Exists(input) ? input : Path.GetDirectoryName(input)!;
        var path = Path.GetFullPath(explicitPath ?? Path.Combine(root, "c4gen.json"));
        if (!File.Exists(path))
        {
            if (explicitPath is not null) throw new C4GenException($"Конфиг не найден: {path}");
            Console.WriteLine($"В {root} нет c4gen.json — проверять нечего (генерация возьмёт умолчания; c4gen init создаст конфиг).");
            return 0;
        }
        var report = ConfigLinks.Report(path, File.ReadAllText(path), Path.GetDirectoryName(path)!);
        if (report.Failed) Console.Error.Write(report.Text);
        else Console.Write(report.Text);
        return report.Failed ? 1 : 0;
    }

    /// <summary>Progress&lt;T&gt; шлёт в пул потоков; для консоли нужен синхронный вызов по порядку.</summary>
    private sealed class SyncProgress(Action<EngineProgress> handler) : IProgress<EngineProgress>
    {
        public void Report(EngineProgress value) => handler(value);
    }
}
