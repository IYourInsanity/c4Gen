using Tools.C4Gen.Config;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Diagnose;

/// <param name="ZipPath">Архив для отправки; null — не создан (остались утечки).</param>
/// <param name="PreviewDir">Те же файлы без архива — посмотреть перед отправкой.</param>
/// <param name="Redacted">Сколько исходных имён дочищено последним проходом (пришли мимо обезличивания).</param>
/// <param name="Leaks">Что осталось после дочистки (исходные строки — только для локального вывода).</param>
public sealed record DiagnoseResult(
    string? ZipPath,
    string PreviewDir,
    string MappingPath,
    IReadOnlyList<Suspect> Suspects,
    int Redacted,
    IReadOnlyList<string> Leaks,
    int Pseudonyms);

/// <summary>
/// Диагностический отчёт для доработки c4gen: подозрительные места модели и сама модель — обезличенно.
/// <list type="bullet">
/// <item>diagnostics.md — сводка и подозрения (для чтения);</item>
/// <item>model.json — проекты, элементы, связи с основаниями, маршруты шлюзов, подозрения (для воспроизведения);</item>
/// <item>config.json — c4gen.json с обезличенными значениями.</item>
/// </list>
/// Всё лежит в &lt;out&gt;/.c4gen/diagnostics: preview/ — посмотреть, *.zip — отправить, mapping.json — расшифровка (не отправлять).
/// </summary>
public static class DiagnosticReport
{
    public const string MappingFile = "mapping.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string DirOf(string outDir) => Path.Combine(outDir, ".c4gen", "diagnostics");

    public static DiagnoseResult Create(EngineResult r, DateTimeOffset? now = null)
    {
        var dir = DirOf(r.OutputDir);
        Directory.CreateDirectory(dir);
        var mappingPath = Path.Combine(dir, MappingFile);
        var anon = Anonymizer.Load(mappingPath, r.RootDir);
        Seed(anon, r);

        var suspects = DiagnosticChecks.Run(r);
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["diagnostics.md"] = Markdown(r, suspects, anon),
            ["model.json"] = ModelJson(r, suspects, anon, now ?? DateTimeOffset.Now),
        };
        if (r.ConfigPath is { } configPath && File.Exists(configPath) && ConfigJson(configPath, anon) is { } config)
            files["config.json"] = config;

        // последний рубеж: исходные имена, пришедшие мимо обезличивания, — дочистить и убедиться, что их нет
        var redacted = 0;
        foreach (var name in files.Keys.ToList())
        {
            var (text, count) = anon.Redact(files[name]);
            files[name] = text;
            redacted += count;
        }
        var leaks = files.Values.SelectMany(text => anon.FindLeaks(text)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

        var preview = Path.Combine(dir, "preview");
        if (Directory.Exists(preview)) Directory.Delete(preview, recursive: true);
        Directory.CreateDirectory(preview);
        foreach (var (name, text) in files) File.WriteAllText(Path.Combine(preview, name), text, new UTF8Encoding(false));

        string? zip = null;
        if (leaks.Count == 0)
        {
            zip = Path.Combine(dir, $"c4gen-diagnostics-{(now ?? DateTimeOffset.Now):yyyyMMdd-HHmmss}.zip");
            if (File.Exists(zip)) File.Delete(zip);
            using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
            foreach (var (name, text) in files)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(new UTF8Encoding(false).GetBytes(text));
            }
        }

        anon.Save(mappingPath);
        return new DiagnoseResult(zip, preview, mappingPath, suspects, redacted, leaks, anon.Count);
    }

    /// <summary>Расшифровать псевдонимы (W07, w12_service) по таблице профиля.</summary>
    public static string Decode(string outDir, string rootDir, string text) =>
        Anonymizer.Load(Path.Combine(DirOf(outDir), MappingFile), rootDir).Decode(text);

    /// <summary>Что точно не должно попасть в отчёт: имена проектов и солюшенов, заголовки, слова компании, пользователь, корень.</summary>
    private static void Seed(Anonymizer anon, EngineResult r)
    {
        foreach (var project in r.Projects.Values)
        {
            anon.AddCompanyWord(project.Name.Split('.', '-', '_')[0]);
            anon.AddSensitive(project.Name);
        }
        foreach (var solution in r.Solutions)
        {
            var name = Path.GetFileNameWithoutExtension(solution);
            anon.AddCompanyWord(name.Split('.', '-', '_')[0]);
            anon.AddSensitive(name);
        }
        foreach (var element in r.Model.AllElements())
        {
            anon.AddSensitive(element.Title);
            if (element.Description is { Length: > 0 } description && description.Length <= 80) anon.AddSensitive(description);
        }
        anon.AddSensitive(r.Model.Title);
        foreach (var entry in r.Config.Elements)
        {
            anon.AddSensitive(entry.Title);
            if (!ElementRegistry.IsResource(entry))
                foreach (var host in entry.Find.Where(f => f.By is ResourceFind.Section or ResourceFind.Code && f.Value.Length > 0)) anon.AddSensitive(host.Value.Trim('*', '.'));
        }
        foreach (var actor in r.Config.Actors) anon.AddSensitive(actor.Title);
        anon.AddSensitive(Environment.UserName);
        anon.AddSensitive(Environment.MachineName);
        anon.AddSensitive(Path.GetFileName(r.RootDir.TrimEnd('\\', '/')));
        anon.AddSensitive(r.RootDir.TrimEnd('\\', '/'));
    }

    // ================================================================== diagnostics.md

    private static string Markdown(EngineResult r, List<Suspect> suspects, Anonymizer a)
    {
        var model = r.Model;
        var elements = model.AllElements().ToList();
        var sb = new StringBuilder();
        sb.Append("# Диагностика c4gen\n\n");
        sb.Append("Обезличенный отчёт для доработки генератора: где c4gen, возможно, построил модель неверно. ");
        sb.Append("Имена заменены псевдонимами (W07, w12) — одинаковыми во всём отчёте; общие слова (Api, Gateway, Service), ");
        sb.Append("публичные пакеты и технологии оставлены. Расшифровка — только у автора отчёта: `c4gen decode <текст>`.\n\n");

        sb.Append("## Сводка\n\n| Что | Сколько |\n|---|---|\n");
        sb.Append($"| c4gen | {Version()} |\n");
        sb.Append($"| Анализаторы | {string.Join(", ", r.Analyzers.Where(x => x.Enabled).Select(x => x.Id))} |\n");
        sb.Append($"| Солюшены | {r.Solutions.Count} |\n");
        sb.Append($"| Проекты | {r.Projects.Count} ({Counts(r.Projects.Values.Select(p => p.IsFrontend ? "Frontend" : p.Kind.ToString()))}) |\n");
        sb.Append($"| Элементы | {elements.Count} ({Counts(elements.Select(e => e.Kind))}) |\n");
        sb.Append($"| Связи | {model.Relations.Count} ({Counts(model.Relations.Select(x => x.Kind ?? "depends"))}), по догадке: {model.Relations.Count(x => x.Inferred)} |\n");
        sb.Append($"| Подозрения | {suspects.Count}: высокие {suspects.Count(s => s.Level == SuspectLevel.High)}, " +
                  $"средние {suspects.Count(s => s.Level == SuspectLevel.Medium)}, низкие {suspects.Count(s => s.Level == SuspectLevel.Low)} |\n\n");

        if (suspects.Count > 0)
        {
            sb.Append("## Подозрения\n\n");
            foreach (var group in suspects.GroupBy(s => s.Code).OrderByDescending(g => g.Max(s => s.Level)).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                sb.Append($"### {group.Key} · {group.First().Title} ({group.Count()})\n\n");
                foreach (var s in group.Take(50))
                {
                    sb.Append($"- **{Level(s.Level)}** `{a.Text(s.Subject)}`\n");
                    foreach (var detail in s.Details) sb.Append($"  - {a.Text(detail)}\n");
                }
                if (group.Count() > 50) sb.Append($"- … ещё {group.Count() - 50} (все — в model.json)\n");
                sb.Append('\n');
            }
        }

        ReportWriter.WriteLibraryHomes(sb, r.Diagnostics, value => a.Text(value));

        sb.Append("## Контейнеры\n\n| Элемент | Откуда | Технология | Связей |\n|---|---|---|---|\n");
        var rows = r.Diagnostics.Containers.GroupBy(c => c.Element, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var container in elements.Where(e => e.Kind == "container").OrderBy(e => e.Fqn, StringComparer.Ordinal))
        {
            var count = model.Relations.Count(x => Within(x.Source, container.Fqn) || Within(x.Target, container.Fqn));
            var kind = rows.GetValueOrDefault(container.Fqn)?.Kind ?? container.Metadata.GetValueOrDefault("analyzer") ?? "—";
            sb.Append($"| `{a.Text(container.Fqn)}` | {kind} | {a.Text(container.Technology ?? "—")} | {count} |\n");
        }
        sb.Append('\n');

        sb.Append("## Как читать\n\n");
        sb.Append("- **Высокие** — почти наверняка ошибка генератора (например, шлюз с базой данных только из-за чужой библиотеки).\n");
        sb.Append("- **Средние** — стоит посмотреть: догадки, вызовы без адресата, циклы, изолированные контейнеры.\n");
        sb.Append("- **Низкие** — справочно: общие библиотеки, автоматически созданные системы, мёртвые правила конфига.\n");
        sb.Append("- Полная модель со связями и основаниями — model.json, конфиг — config.json.\n");
        return sb.ToString();
    }

    private static bool Within(string fqn, string container) =>
        fqn == container || fqn.StartsWith(container + ".", StringComparison.Ordinal);

    private static string Level(SuspectLevel level) => level switch
    {
        SuspectLevel.High => "высокое",
        SuspectLevel.Medium => "среднее",
        _ => "низкое",
    };

    private static string Counts(IEnumerable<string> values) =>
        string.Join(", ", values.GroupBy(v => v, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}"));

    private static string Version() =>
        typeof(DiagnosticReport).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(DiagnosticReport).Assembly.GetName().Version?.ToString()
        ?? "?";

    // ================================================================== model.json

    private static string ModelJson(EngineResult r, List<Suspect> suspects, Anonymizer a, DateTimeOffset now)
    {
        var model = r.Model;
        var root = new JsonObject
        {
            ["format"] = "c4gen-diagnostics/1",
            ["c4gen"] = Version(),
            ["createdAt"] = now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            ["analyzers"] = Arr(r.Analyzers.Select(x => (JsonNode?)new JsonObject { ["id"] = x.Id, ["enabled"] = x.Enabled })),
            ["solutions"] = Arr(r.Solutions.Select(s => (JsonNode?)a.FilePath(s))),
        };

        root["projects"] = Arr(r.Projects.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p =>
        {
            var o = new JsonObject
            {
                ["name"] = a.Text(p.Name),
                ["kind"] = p.IsFrontend ? "Frontend" : p.Kind.ToString(),
                ["path"] = a.FilePath(p.FullPath),
                ["tfm"] = p.TargetFramework,
                ["solutions"] = Arr(p.Solutions.Select(s => (JsonNode?)a.FilePath(s))),
                ["references"] = Arr(p.ProjectReferences.Select(x => (JsonNode?)a.FilePath(x))),
                ["packages"] = Arr(p.Packages.Select(x => (JsonNode?)a.Package(x))),
                ["container"] = model.ContainerOfProject.GetValueOrDefault(p.FullPath) is { } c ? a.Text(c.Fqn) : null,
                ["facts"] = Arr(p.Facts.GroupBy(f => f.Kind.ToString()).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => (JsonNode?)new JsonObject { ["kind"] = g.Key, ["count"] = g.Count() })),
            };
            return (JsonNode?)o;
        }));

        root["elements"] = Arr(model.AllElements().Select(e =>
        {
            var o = new JsonObject
            {
                ["fqn"] = a.Text(e.Fqn),
                ["kind"] = e.Kind,
                ["technology"] = e.Technology is null ? null : a.Text(e.Technology),
                ["tags"] = Arr(e.Tags.Select(t => (JsonNode?)a.Text(t))),
                ["solution"] = e.OwningSolution is null ? null : a.FilePath(e.OwningSolution),
            };
            if (e.Metadata.Count > 0)
            {
                var metadata = new JsonObject();
                foreach (var (key, value) in e.Metadata) metadata[key] = a.Text(value);
                o["metadata"] = metadata;
            }
            if (model.FactProjectsOf.TryGetValue(e.Fqn, out var facts))
                o["factProjects"] = Arr(facts.Select(x => (JsonNode?)a.FilePath(x)));
            if (model.ResourceProjectsOf.TryGetValue(e.Fqn, out var resources))
                o["resourceProjects"] = Arr(resources.Select(x => (JsonNode?)a.FilePath(x)));
            return (JsonNode?)o;
        }));

        root["relations"] = Arr(model.Relations.Select(x =>
        {
            var evidence = x.Evidence ?? Array.Empty<string>();
            return (JsonNode?)new JsonObject
            {
                ["source"] = a.Text(x.Source),
                ["target"] = a.Text(x.Target),
                ["kind"] = x.Kind,
                ["technology"] = x.Technology is null ? null : a.Text(x.Technology),
                ["inferred"] = x.Inferred,
                ["tags"] = Arr((x.Tags ?? Array.Empty<string>()).Select(t => (JsonNode?)a.Text(t))),
                ["evidenceCount"] = evidence.Count,
                ["evidence"] = Arr(evidence.Take(10).Select(e => (JsonNode?)a.Text(e))),
            };
        }));

        // правила проекта: что дал каждый файл (имена файлов правил — не код проекта, но обезличиваем как пути)
        if (r.Rules is { } rules)
        {
            root["rules"] = Arr(rules.Files.Select(f => (JsonNode?)new JsonObject
            {
                ["file"] = a.FilePath(f.Name),
                ["elapsedMs"] = (int)f.Elapsed.TotalMilliseconds,
                ["error"] = f.Error is null ? null : a.Text(f.Error),
                ["relations"] = f.Relations.Count,
                ["contracts"] = f.Contracts.Count,
                ["elements"] = f.Elements.Count,
                ["corrections"] = f.Corrections.Count,
                ["declarations"] = Arr(f.Declarations.Select(x => (JsonNode?)a.Text(x.What))),
                ["links"] = Arr(f.Links.Select(l => (JsonNode?)new JsonObject
                {
                    ["linked"] = l.Linked,
                    ["unmatchedFrom"] = l.UnmatchedFrom.Count,
                    ["unmatchedTo"] = l.UnmatchedTo.Count,
                    ["noOwner"] = l.NoOwner,
                    ["examplesFrom"] = Arr(l.UnmatchedFrom.Take(10).Select(k => (JsonNode?)a.Text(k))),
                    ["examplesTo"] = Arr(l.UnmatchedTo.Take(10).Select(k => (JsonNode?)a.Text(k))),
                })),
            }));
        }

        var d = r.Diagnostics;
        root["diagnostics"] = new JsonObject
        {
            ["containers"] = Arr(d.Containers.Select(c => (JsonNode?)new JsonObject
            {
                ["project"] = a.Text(c.Project), ["kind"] = c.Kind, ["system"] = a.Text(c.System), ["solution"] = a.Text(c.Solution),
                ["element"] = a.Text(c.Element),
            })),
            ["libraryHomes"] = Arr(d.LibraryHomes.Select(h => (JsonNode?)new JsonObject
            {
                ["library"] = a.Text(h.Library), ["home"] = h.Home is null ? null : a.Text(h.Home), ["usedBy"] = a.Text(h.UsedBy),
                ["reason"] = h.Reason.ToString(),
                ["factRecipient"] = h.FactRecipient is null ? null : a.Text(h.FactRecipient),
                ["facts"] = new JsonObject
                {
                    ["grpcClients"] = h.Facts.GrpcClients, ["httpClients"] = h.Facts.HttpClients,
                    ["messages"] = h.Facts.Messages, ["dbContexts"] = h.Facts.DbContexts,
                },
            })),
            ["gatewayRoutes"] = Arr(d.GatewayRoutes.Select(g => (JsonNode?)new JsonObject
            {
                ["gateway"] = a.Text(g.Gateway), ["route"] = a.Text(g.Route), ["path"] = a.Text(g.Path), ["cluster"] = a.Text(g.Cluster),
                ["source"] = a.Text(g.Source), ["target"] = g.Target is null ? null : a.Text(g.Target), ["method"] = g.Method,
            })),
            ["excluded"] = Arr(d.Excluded.Select(x => (JsonNode?)new JsonObject { ["project"] = a.Text(x.Key), ["reason"] = a.Text(x.Value) })),
            ["sourcesUsed"] = Object(d.SourcesUsed.Select(x => (a.Text(x.Key), (JsonNode?)x.Value))),
            ["prefixes"] = Arr(d.Prefixes.Select(x => (JsonNode?)a.Text(x))),
        };

        root["suspects"] = Arr(suspects.Select(s => (JsonNode?)new JsonObject
        {
            ["code"] = s.Code,
            ["level"] = s.Level.ToString().ToLowerInvariant(),
            ["title"] = s.Title,
            ["subject"] = a.Text(s.Subject),
            ["details"] = Arr(s.Details.Select(x => (JsonNode?)a.Text(x))),
        }));
        return root.ToJsonString(Json);
    }

    private static JsonArray Arr(IEnumerable<JsonNode?> items) => new(items.ToArray());

    private static JsonObject Object(IEnumerable<(string Key, JsonNode? Value)> items)
    {
        var o = new JsonObject();
        foreach (var (key, value) in items) o[key] = value;
        return o;
    }

    // ================================================================== config.json

    /// <summary>c4gen.json: значения — обезличенные, ключи — как есть (имена настроек), кроме ключей elements (имена проектов).</summary>
    private static string? ConfigJson(string path, Anonymizer a)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
        return node is null ? null : Walk(node, null, a)?.ToJsonString(Json);
    }

    private static JsonNode? Walk(JsonNode? node, string? parentKey, Anonymizer a)
    {
        switch (node)
        {
            case JsonObject o:
            {
                var result = new JsonObject();
                foreach (var (key, value) in o)
                {
                    var name = string.Equals(parentKey, "elements", StringComparison.OrdinalIgnoreCase) ? a.Text(key) : key;
                    result[name] = Walk(value, key, a);
                }
                return result;
            }
            case JsonArray array:
                return new JsonArray(array.Select(x => Walk(x, parentKey, a)).ToArray());
            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(a.Text(text));
            default:
                return node?.DeepClone();
        }
    }
}
