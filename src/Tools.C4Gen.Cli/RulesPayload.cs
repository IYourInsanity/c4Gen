using System.Text.Json.Nodes;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Cli;

/// <summary>Ответы worker для вкладки «Правила»: отчёт проверки по файлам и факты для панели «Факты».</summary>
internal static class RulesPayload
{
    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private static JsonArray Items(IEnumerable<JsonObject> items) => new(items.Select(i => (JsonNode?)i).ToArray());

    /// <summary>{type: rules, files: [...], warnings: [...], text}. Ссылки элементов заменены заголовками.</summary>
    public static JsonObject Test(string id, RulesRun? run, string rootDir, string? selected = null, ModelDiffResult? diff = null)
    {
        if (run is null)
            return new JsonObject { ["id"] = id, ["type"] = "rules", ["files"] = new JsonArray(), ["warnings"] = new JsonArray(),
                                    ["text"] = "Правила не выполнялись: rules.enabled = false или режим legacy." };

        var titles = run.Snapshot.Elements.GroupBy(e => e.Ref, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Title, StringComparer.Ordinal);
        foreach (var e in run.Files.SelectMany(f => f.Elements)) titles.TryAdd(RuleRunner.ElementPrefix + e.Id, e.Title);
        string Title(string? reference) => reference is null ? "" : titles.GetValueOrDefault(reference) ?? reference;
        var before = run.Snapshot.Relations.Select(r => (r.From, r.To, Kind: r.Kind ?? "")).ToHashSet();

        var files = run.Files.Select(f => new JsonObject
        {
            ["name"] = f.Name,
            ["previewSummary"] = f.PreviewSummary,
            ["previewFindings"] = Strings(f.PreviewFindings),
            ["unchanged"] = diff?.IsEmpty == true && string.Equals(f.Name, selected, StringComparison.OrdinalIgnoreCase),
            ["difference"] = diff is not null && string.Equals(f.Name, selected, StringComparison.OrdinalIgnoreCase)
                ? Strings(Difference(diff)) : null,
            ["elapsedMs"] = (int)f.Elapsed.TotalMilliseconds,
            ["error"] = f.Error,
            ["produced"] = f.Produced,
            ["declarations"] = Items(f.Declarations.Select(d => new JsonObject { ["what"] = d.What, ["at"] = d.At })),
            ["relations"] = Items(f.Relations
                .GroupBy(r => (r.From, r.To, r.Kind))
                .Select(g => new JsonObject
                {
                    ["from"] = Title(g.Key.From),
                    ["to"] = Title(g.Key.To),
                    ["kind"] = g.Key.Kind,
                    ["title"] = string.Join(", ", g.Select(r => r.Title).OfType<string>().Distinct(StringComparer.Ordinal).Take(5)),
                    ["inferred"] = g.First().Inferred,
                    ["added"] = !before.Contains((g.Key.From, g.Key.To, g.Key.Kind)),
                    ["at"] = g.First().At,
                })),
            ["contracts"] = Items(f.Contracts
                .GroupBy(c => (c.Provide, c.Element, c.Kind))
                .Select(g => new JsonObject
                {
                    ["provide"] = g.Key.Provide,
                    ["element"] = Title(g.Key.Element),
                    ["kind"] = g.Key.Kind,
                    ["keys"] = Strings(g.Select(c => c.Key).Distinct(StringComparer.Ordinal).Take(20)),
                    ["count"] = g.Count(),
                    ["at"] = g.First().At,
                })),
            ["elements"] = Items(f.Elements.Select(e => new JsonObject { ["title"] = e.Title, ["c4"] = e.C4, ["parent"] = Title(e.Parent), ["at"] = e.At })),
            ["corrections"] = Items(f.Corrections.Select(c => new JsonObject
            {
                ["kind"] = c.Kind,
                ["text"] = c.Kind switch
                {
                    "unrelate" => $"from = {c.From ?? "*"}, to = {c.To ?? "*"}" + (c.RelationKind is null ? "" : $", kind = {c.RelationKind}") +
                                  (f.Removed.TryGetValue(c.At, out var n) ? $": убрано {n}" : ""),
                    "tag" => $"{Title(c.Element)}: тег {c.Text}",
                    _ => $"{Title(c.Element)}: описание",
                },
                ["empty"] = c.Kind == "unrelate" && f.Removed.TryGetValue(c.At, out var removed) && removed == 0,
                ["at"] = c.At,
            })),
            ["links"] = Items(f.Links.Select(l => new JsonObject
            {
                ["at"] = l.At,
                ["linked"] = l.Linked,
                ["noOwner"] = l.NoOwner,
                ["self"] = l.Self,
                ["unmatchedFrom"] = Strings(l.UnmatchedFrom.Take(50)),
                ["unmatchedFromCount"] = l.UnmatchedFrom.Count,
                ["unmatchedTo"] = Strings(l.UnmatchedTo.Take(50)),
                ["unmatchedToCount"] = l.UnmatchedTo.Count,
            })),
            ["output"] = Items(f.Output.Select(o => new JsonObject { ["kind"] = o.Kind, ["at"] = o.At, ["text"] = o.Text })),
        });

        return new JsonObject
        {
            ["id"] = id,
            ["type"] = "rules",
            ["rootDir"] = rootDir,
            ["files"] = Items(files),
            ["warnings"] = Strings(run.Warnings()),
            ["text"] = run.Render(),
        };
    }

    private static IEnumerable<string> Difference(ModelDiffResult diff)
    {
        static string Sign(ChangeKind kind) => kind switch { ChangeKind.Added => "+", ChangeKind.Removed => "−", _ => "~" };
        if (diff.IsEmpty) yield return "Модель не изменится.";
        if (diff.Relations.Count > 0)
            yield return $"Связи: +{diff.Relations.Count(r => r.Kind == ChangeKind.Added)} · −{diff.Relations.Count(r => r.Kind == ChangeKind.Removed)} · изменено {diff.Relations.Count(r => r.Kind == ChangeKind.Changed)}";
        foreach (var e in diff.Elements)
            yield return $"{Sign(e.Kind)} {e.Fqn} · {e.Title} {e.Detail}".TrimEnd();
        foreach (var r in diff.Relations)
            yield return $"{Sign(r.Kind)} {r.Source} → {r.Target} [{r.RelationKind ?? "зависимость"}] {r.Title} {r.Detail}".TrimEnd();
    }

    /// <summary>{type: facts, kinds: [{kind, count}], facts: [...] вида kind (до limit)}. Без kind — только виды.</summary>
    public static JsonObject Facts(string id, RulesRun? run, string? kind, int limit)
    {
        var snapshot = run?.Snapshot;
        var titles = snapshot?.Elements.GroupBy(e => e.Ref, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Title, StringComparer.Ordinal)
                     ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var units = snapshot?.Units.GroupBy(u => u.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var facts = snapshot?.Facts ?? [];

        var kinds = facts.GroupBy(f => f.Kind, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new JsonObject { ["kind"] = g.Key, ["count"] = g.Count() });

        var normalized = kind?.Trim();
        var selected = string.IsNullOrEmpty(normalized)
            ? new List<RuleFact>()
            : facts.Where(f => f.Kind == normalized || f.Kind.Replace('.', '_').Replace('-', '_') == normalized).ToList();

        return new JsonObject
        {
            ["id"] = id,
            ["type"] = "facts",
            ["kinds"] = Items(kinds),
            ["total"] = selected.Count,
            ["facts"] = Items(selected.Take(Math.Max(1, limit)).Select(f => new JsonObject
            {
                ["kind"] = f.Kind,
                ["value"] = f.Value,
                ["detail"] = f.Attrs.GetValueOrDefault("detail"),
                ["extra"] = f.Attrs.GetValueOrDefault("extra"),
                ["project"] = units.GetValueOrDefault(f.Unit) ?? f.Unit,
                ["owner"] = f.Owner is null ? null : titles.GetValueOrDefault(f.Owner) ?? f.Owner,
                ["analyzer"] = f.Analyzer,
                ["file"] = f.File,
                ["line"] = f.Line,
            })),
        };
    }
}
