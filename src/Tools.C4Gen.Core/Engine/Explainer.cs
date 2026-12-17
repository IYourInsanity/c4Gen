using System.Text;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Engine;

/// <summary>
/// «Почему на схеме эта связь/элемент?»: по fqn, id, заголовку или имени проекта находит элемент
/// и перечисляет входящие/исходящие связи с доказательствами (файл:строка).
/// </summary>
public static class Explainer
{
    public static IReadOnlyList<C4Element> Find(C4Model model, string reference)
    {
        var all = model.AllElements().ToList();
        var exact = all.Where(e => string.Equals(e.Fqn, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact;
        return all.Where(e =>
                string.Equals(e.Id, reference, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Title, reference, StringComparison.OrdinalIgnoreCase)
                || (e.Metadata.TryGetValue("project", out var project) && string.Equals(project, reference, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public static string Explain(EngineResult result, string reference)
    {
        var sb = new StringBuilder();
        var found = Find(result.Model, reference);
        if (found.Count == 0)
            return $"Элемент '{reference}' не найден. Можно указать fqn, id, заголовок или имя проекта.\n";

        foreach (var element in found)
        {
            sb.Append($"{element.Fqn}  [{element.Kind}] {element.Title}\n");
            if (!string.IsNullOrWhiteSpace(element.Technology)) sb.Append($"  технология: {element.Technology}\n");
            if (element.Tags.Count > 0) sb.Append($"  теги: {string.Join(' ', element.Tags.Select(t => "#" + t))}\n");
            foreach (var (key, value) in element.Metadata) sb.Append($"  {key}: {value}\n");

            if (result.Diagnostics.GatewayRuns.FirstOrDefault(g => g.Gateway == element.Fqn) is { } gateway)
            {
                sb.Append($"  Шлюз: файлов {gateway.Files.Count}, маршрутов из кода {gateway.CodeRoutes}, всего {gateway.Routes.Count}\n");
                foreach (var file in gateway.Files)
                    sb.Append($"    {file.File} · {file.Section ?? "—"} · маршрутов {file.Routes}, кластеров {file.Clusters}{(file.Note is null ? "" : " · " + file.Note)}\n");
                foreach (var route in gateway.Routes)
                    sb.Append($"    {route.Route} {route.Prefix} → {route.Target ?? "нет цели"} [{route.How}]{(route.Address is null ? "" : " · " + route.Address)}\n");
            }

            var prefix = element.Fqn + ".";
            bool Inside(string fqn) => fqn == element.Fqn || fqn.StartsWith(prefix, StringComparison.Ordinal);

            var outgoing = result.Model.Relations.Where(r => Inside(r.Source) && !Inside(r.Target)).ToList();
            var incoming = result.Model.Relations.Where(r => Inside(r.Target) && !Inside(r.Source)).ToList();
            Section(sb, "исходящие", outgoing, r => r.Target);
            Section(sb, "входящие", incoming, r => r.Source);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static void Section(StringBuilder sb, string title, List<C4Relation> relations, Func<C4Relation, string> other)
    {
        if (relations.Count == 0) return;
        sb.Append($"\n  {title} ({relations.Count}):\n");
        foreach (var r in relations.OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(other, StringComparer.Ordinal))
        {
            sb.Append($"    -[{r.Kind ?? "depends"}]-> {other(r)}  «{r.Title}»{(r.Inferred ? "  #inferred" : "")}\n");
            foreach (var evidence in r.Evidence ?? []) sb.Append($"        • {evidence}\n");
        }
    }
}
