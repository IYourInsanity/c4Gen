using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Cli;

/// <summary>
/// Режим для Desktop: процесс живёт, команды — JSON-строки в stdin, ответы — JSON-строки в stdout.
/// Desktop не грузит MSBuild/Roslyn в свой процесс (изоляция версий SDK, падения, память).
///
/// Запросы:
///   {"id":"1","cmd":"generate","inputs":["C:/src/acme"],"config":null,"out":null,"check":false,"noCache":false}
///   {"id":"2","cmd":"explain","ref":"acme.payments","inputs":[...]}
///   {"id":"3","cmd":"cancel","target":"1"}
///   {"id":"4","cmd":"schema"} | {"id":"5","cmd":"ping"} | {"cmd":"exit"}
///   {"id":"6","cmd":"analyze","inputs":[...],"packages":true,"code":false}  → {"type":"quality", ...отчёт качества}
///     code — перед отчётом проверить код сторонними анализаторами (dotnet build с Sonar, минуты)
///   {"id":"7","cmd":"acceptquality","inputs":[...],"entries":[{fingerprint,ruleId,subject}],"packagesAudited":true}
///   {"id":"8","cmd":"rules","mode":"test","only":"grpc","inputs":[...]}  → {"type":"rules", files:[…], warnings:[…], text}
///   {"id":"9","cmd":"rules","mode":"facts","kind":"grpc.client","limit":20000,"inputs":[...]}  → {"type":"facts", kinds:[…], facts:[…]}
///   {"id":"10","cmd":"rules","mode":"preview","file":".c4gen/rules/a.lua","code":"print(1)","all":false,"inputs":[...]}
/// Ответы:
///   {"id":"1","type":"progress","stage":"Analyze","message":"Acme.Payments","current":3,"total":12}
///   {"id":"1","type":"result", ...сводка, элементы, связи, диагностика...}
///   {"id":"1","type":"error","message":"..."}  |  {"id":"1","type":"cancelled"}
/// </summary>
internal static class Worker
{
    private static readonly object WriteLock = new();
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Running = new();

    // Явный UTF-8 в обе стороны: кодовая страница консоли Windows (cp866/1251) ломает кириллицу в путях.
    private static readonly TextReader Input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
    private static readonly TextWriter Output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

    private static readonly JsonSerializerOptions Json = new(C4GenConfig.JsonOptions) { WriteIndented = false };

    public static async Task<int> RunAsync()
    {
        Send(new JsonObject { ["type"] = "ready", ["version"] = typeof(Worker).Assembly.GetName().Version?.ToString() });
        var tasks = new List<Task>();

        while (await Input.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? request;
            try
            {
                request = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException ex)
            {
                Send(new JsonObject { ["type"] = "error", ["message"] = "Некорректный JSON: " + ex.Message });
                continue;
            }
            if (request is null) continue;

            var id = request["id"]?.GetValue<string>() ?? "";
            var cmd = request["cmd"]?.GetValue<string>() ?? "";
            switch (cmd)
            {
                case "exit":
                    foreach (var cts in Running.Values) cts.Cancel();
                    await Task.WhenAll(tasks);
                    return 0;
                case "ping":
                    Send(new JsonObject { ["id"] = id, ["type"] = "pong" });
                    break;
                case "cancel":
                    if (request["target"]?.GetValue<string>() is { } target && Running.TryGetValue(target, out var running)) running.Cancel();
                    break;
                case "schema":
                    Send(new JsonObject { ["id"] = id, ["type"] = "schema", ["schema"] = JsonNode.Parse(ConfigSchema.Generate()) });
                    break;
                case "snapshots" or "diff" or "setbase":
                    Send(Snapshots(id, cmd, request));
                    break;
                case "acceptquality" or "clearquality":
                    Send(AcceptQuality(id, cmd, request));
                    break;
                case "generate" or "check" or "explain" or "scaffold" or "analyze" or "rules" or "template":
                    tasks.RemoveAll(t => t.IsCompleted);
                    tasks.Add(Task.Run(() => Execute(id, cmd, request)));
                    break;
                default:
                    Send(new JsonObject { ["id"] = id, ["type"] = "error", ["message"] = $"Неизвестная команда: {cmd}" });
                    break;
            }
        }

        await Task.WhenAll(tasks);
        return 0;
    }

    private static void Execute(string id, string cmd, JsonObject request)
    {
        using var cts = new CancellationTokenSource();
        Running[id] = cts;
        try
        {
            var inputs = request["inputs"] is JsonArray array
                ? array.Select(n => n?.GetValue<string>()).OfType<string>().Select(p => Path.GetFullPath(p)).ToList()
                : [];
            var options = new EngineOptions
            {
                Inputs = inputs,
                EnvironmentOverride = request["environment"]?.GetValue<string>(),
                ConfigPath = request["config"]?.GetValue<string>(),
                OutputDir = request["out"]?.GetValue<string>(),
                Check = cmd != "generate" || request["check"]?.GetValue<bool>() == true,
                NoCache = request["noCache"]?.GetValue<bool>() == true,
                Analyzers = request["analyzers"]?.GetValue<string>() switch
                {
                    "process" => AnalyzerMode.Process,
                    "legacy" => AnalyzerMode.Legacy,
                    _ => AnalyzerMode.InProcess,
                },
            };
            if (cmd == "template")
            {
                Send(Commands.TemplateRequest(id, options, request, cts.Token));
                return;
            }
            // правила: проверка без записи, отчёт по файлам; факты — снимок для панели «Факты»
            Tools.C4Gen.Rules.RulesRun? rulesRun = null;
            var rulesMode = request["mode"]?.GetValue<string>() ?? "test";
            if (cmd == "rules")
            {
                options = options with
                {
                    Check = true,
                    RulesReport = r => rulesRun = r,
                    RulesOnly = rulesMode == "test" ? request["only"]?.GetValue<string>() : null,
                    RulesInline = rulesMode == "facts" ? new Tools.C4Gen.Rules.RuleFile("rules-facts", "") : null,
                };
            }
            var progress = new SyncProgress(p => Send(new JsonObject
            {
                ["id"] = id, ["type"] = "progress", ["stage"] = p.Stage.ToString(), ["message"] = p.Message,
                ["current"] = p.Current, ["total"] = p.Total,
            }));

            if (cmd == "rules" && rulesMode == "preview")
            {
                var draft = request["file"]?.GetValue<string>() is { } name
                    ? new Tools.C4Gen.Rules.RuleFile(name, request["code"]?.GetValue<string>() ?? throw new C4GenException("Нет текста правила."))
                    : null;
                var all = request["all"]?.GetValue<bool>() == true;
                var structure = request["structureFile"]?.GetValue<string>() is { } structureFile
                    ? new Tools.C4Gen.Rules.RuleFile(structureFile, request["structureText"]?.GetValue<string>() ?? throw new C4GenException("Нет текста структуры."))
                    : null;
                var preview = Tools.C4Gen.Rules.RulePreview.Check(options, draft, all, progress, cts.Token, structure);
                Send(RulesPayload.Test(id, preview.Report, preview.RootDir, all ? null : draft?.Name, preview.Diff));
                return;
            }

            var result = C4GenEngine.Run(options, progress, cts.Token);
            if (cmd == "rules")
            {
                Send(rulesMode == "facts"
                    ? RulesPayload.Facts(id, rulesRun, request["kind"]?.GetValue<string>(), request["limit"]?.GetValue<int>() ?? 20000)
                    : RulesPayload.Test(id, rulesRun, result.RootDir));
                return;
            }
            if (cmd == "analyze")
            {
                var report = QualityAnalyzer.Run(result, new QualityOptions
                {
                    AuditPackages = request["packages"]?.GetValue<bool>(),
                    CodeAnalysis = request["code"]?.GetValue<bool>() == true,
                    Progress = m => Send(new JsonObject { ["id"] = id, ["type"] = "progress", ["stage"] = "Quality", ["message"] = m }),
                }, cts.Token, out var templateRules);
                if (!options.Check) QualityHeatmap.Save(result.OutputDir, result.Model, result.Model.Title, report);
                Send(QualityPayload(id, "quality", result, report, templateRules));
                return;
            }
            if (cmd == "scaffold")
            {
                // Desktop показывает предложение и разницу, применяет сам (или через Merge).
                var proposal = ConfigScaffolder.Propose(result);
                var changes = new List<string>();
                var merged = result.ConfigPath is null ? proposal.Config : ConfigScaffolder.Merge(C4GenConfig.Load(result.ConfigPath), proposal.Config, changes);
                Send(new JsonObject
                {
                    ["id"] = id, ["type"] = "scaffold", ["configPath"] = result.ConfigPath,
                    ["proposed"] = JsonNode.Parse(merged.SerializeMinimal()),
                    ["changes"] = new JsonArray(changes.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                    ["notes"] = new JsonArray(proposal.Notes.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
                });
                return;
            }
            if (cmd == "explain")
            {
                Send(new JsonObject { ["id"] = id, ["type"] = "explain", ["text"] = Explainer.Explain(result, request["ref"]?.GetValue<string>() ?? "") });
                return;
            }
            Send(Describe(id, result, save: !options.Check));
        }
        catch (OperationCanceledException)
        {
            Send(new JsonObject { ["id"] = id, ["type"] = "cancelled" });
        }
        catch (Exception ex)
        {
            Send(new JsonObject { ["id"] = id, ["type"] = "error", ["message"] = ex.Message, ["detail"] = ex.ToString() });
        }
        finally
        {
            Running.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Снимки и разница (без анализа): snapshots → список; diff {from,to} → изменения; setbase {snapshot} → база.
    /// </summary>
    private static JsonObject Snapshots(string id, string cmd, JsonObject request)
    {
        try
        {
            var inputs = request["inputs"] is JsonArray array
                ? array.Select(n => n?.GetValue<string>()).OfType<string>().Select(p => Path.GetFullPath(p)).ToList()
                : [];
            var outDir = C4GenEngine.ResolveOutputDir(new EngineOptions
            {
                Inputs = inputs,
                ConfigPath = request["config"]?.GetValue<string>(),
                OutputDir = request["out"]?.GetValue<string>(),
            });

            if (cmd == "setbase" && request["snapshot"]?.GetValue<string>() is { } baseId) SnapshotStore.SetBase(outDir, baseId);
            if (cmd is "snapshots" or "setbase")
                return JsonSerializer.SerializeToNode(new { id, type = "snapshots", outDir, snapshots = SnapshotStore.List(outDir) }, Json)!.AsObject();

            var from = SnapshotStore.Load(outDir, request["from"]?.GetValue<string>() ?? "")
                       ?? throw new InvalidOperationException("Снимок «было» не найден.");
            var to = SnapshotStore.Load(outDir, request["to"]?.GetValue<string>() ?? "")
                     ?? throw new InvalidOperationException("Снимок «стало» не найден.");
            var diff = ModelDiff.Compare(from, to);
            return JsonSerializer.SerializeToNode(new
            {
                id, type = "diff", diff.From, diff.To,
                Elements = diff.Elements.Select(e => new { Kind = e.Kind.ToString(), e.Fqn, e.Title, e.Detail }),
                Relations = diff.Relations.Select(r => new { Kind = r.Kind.ToString(), r.Source, r.Target, r.RelationKind, r.Title, r.Detail }),
                Files = diff.Files.Select(f => new { Kind = f.Kind.ToString(), f.Path, f.Added, f.Removed, Lines = f.Lines.Select(l => new { Op = l.Op.ToString(), l.Text }) }),
                diff.ConfirmedGuesses,
                Markdown = ModelDiff.ToMarkdown(diff),
            }, Json)!.AsObject();
        }
        catch (Exception ex)
        {
            return new JsonObject { ["id"] = id, ["type"] = "error", ["message"] = ex.Message };
        }
    }

    private static JsonObject QualityPayload(string id, string type, EngineResult r, QualityReport report,
        IReadOnlyList<QualityRule> templateRules) =>
        JsonSerializer.SerializeToNode(new
        {
            id,
            type,
            r.OutputDir,
            report.CreatedAt,
            report.Findings,
            report.Notes,
            report.HasBaseline,
            report.Fixed,
            report.PackagesAudited,
            report.UnavailableSources,
            report.CodeAnalysis,
            Rules = QualityRules.All.Concat(templateRules),
            Markdown = QualityOutput.ToMarkdown(report),
            Sarif = QualityOutput.ToSarif(report),
        }, Json)!.AsObject();

    /// <summary>Принять находки как базовую линию (их отпечатки присылает Desktop) или сбросить её.</summary>
    private static JsonObject AcceptQuality(string id, string cmd, JsonObject request)
    {
        try
        {
            var inputs = request["inputs"] is JsonArray array
                ? array.Select(n => n?.GetValue<string>()).OfType<string>().Select(p => Path.GetFullPath(p)).ToList()
                : [];
            var outDir = C4GenEngine.ResolveOutputDir(new EngineOptions
            {
                Inputs = inputs,
                ConfigPath = request["config"]?.GetValue<string>(),
                OutputDir = request["out"]?.GetValue<string>(),
            });
            if (cmd == "clearquality")
            {
                QualityBaseline.Clear(outDir);
                return new JsonObject { ["id"] = id, ["type"] = "accepted", ["count"] = 0 };
            }
            var entries = request["entries"]?.Deserialize<List<BaselineEntry>>(Json) ?? [];
            // источники без отчётов в этот раз: их записи из старой базы сохраняются
            var keep = request["unavailableSources"] is JsonArray sources
                ? sources.Select(n => n?.GetValue<string>()).OfType<string>().ToList()
                : new List<string>();
            var baseline = QualityBaseline.Save(outDir, entries, request["packagesAudited"]?.GetValue<bool>() == true, keep);
            return new JsonObject { ["id"] = id, ["type"] = "accepted", ["count"] = baseline.Entries.Count, ["path"] = QualityBaseline.PathOf(outDir) };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["id"] = id, ["type"] = "error", ["message"] = ex.Message };
        }
    }

    /// <summary>Всё, что нужно Desktop для дерева, списка связей и отчёта с действиями «исправить в конфиге».</summary>
    private static JsonObject Describe(string id, EngineResult r, bool save)
    {
        var d = r.Diagnostics;
        // быстрые архитектурные правила — при каждой генерации; пакеты — только по команде analyze
        QualityReport? quality;
        IReadOnlyList<QualityRule> templateRules = [];
        try
        {
            quality = QualityAnalyzer.Run(r, new QualityOptions { AuditPackages = false }, default, out templateRules);
            if (save) QualityHeatmap.Save(r.OutputDir, r.Model, r.Model.Title, quality);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            d.Warnings.Add("Анализ качества: " + ex.Message);
            quality = null;
        }
        var payload = new
        {
            id,
            type = "result",
            r.RootDir,
            r.OutputDir,
            r.ConfigPath,
            r.Solutions,
            Ecosystems = r.Analyzers.Select(a => new { a.Id, a.Name, a.Detected, a.Enabled, a.Reason }),
            r.Changes,
            r.UpToDate,
            r.CacheHits,
            r.CacheMisses,
            r.SnapshotId,
            environment = r.Config.Scan.Environment ?? "",
            Sources = d.SourcesUsed,
            Elements = r.Model.AllElements().Select(e => new
            {
                e.Fqn, e.Kind, e.Title, e.Technology, e.Description,
                Tags = e.Tags.ToList(),
                Metadata = e.Metadata,
                Solutions = e.AllSolutions.Count > 0 ? e.AllSolutions.ToList() : e.Solution is null ? new List<string>() : new List<string> { e.Solution },
                Path = e.Metadata.TryGetValue("path", out var path) ? Path.GetFullPath(Path.Combine(r.RootDir, path)) : null,
            }),
            Relations = r.Model.Relations.Select(x => new { x.Source, x.Target, x.Kind, x.Title, x.Technology, x.Evidence, x.Inferred, x.Tags }),
            Issues = new
            {
                UnresolvedHttp = d.UnresolvedHttp,
                Ambiguous = d.Ambiguous,
                AutoExternal = d.AutoExternalSystems,
                UnmatchedFrontendCalls = d.UnmatchedFrontendCalls,
                WeakFrontendStrings = d.WeakFrontendStrings,
                UnconsumedMessages = d.UnconsumedMessages,
                UnpublishedMessages = d.UnpublishedMessages,
                UnmatchedGrpcClients = d.UnmatchedGrpcClients,
                GatewayRoutes = d.GatewayRoutes,
                Orphans = d.Orphans,
                Renamed = d.RenamedElements.Select(x => new { x.Old, x.New }),
                Inferred = d.InferredMatches,
                SharedPublishers = d.SharedPublishers,
                LibraryHomes = d.LibraryHomes,
                Warnings = d.Warnings.Distinct().ToList(),
            },
            Quality = quality is null ? null : QualityPayload(id, "quality", r, quality, templateRules),
            // реестр «Элементы» против модели: Desktop показывает «найдено N новых» и окно предпросмотра
            r.Registry,
        };
        return JsonSerializer.SerializeToNode(payload, Json)!.AsObject();
    }

    private static void Send(JsonNode node)
    {
        var text = node.ToJsonString(Json);
        lock (WriteLock)
        {
            Output.WriteLine(text);
        }
    }

    private sealed class SyncProgress(Action<EngineProgress> handler) : IProgress<EngineProgress>
    {
        public void Report(EngineProgress value) => handler(value);
    }
}
