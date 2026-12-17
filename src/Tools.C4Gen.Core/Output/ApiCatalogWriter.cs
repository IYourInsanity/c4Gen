using System.Text;
using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Output;

/// <summary>
/// catalog/api.md — таблица эндпоинтов по сервисам (удобно класть в Obsidian),
/// catalog/api.snapshot.json — снимок для сравнения: что добавилось, удалилось, изменилось с прошлого запуска.
/// «Изменилось» — поменялось описание операции в спеке (параметры, ответы, summary);
/// изменения только в общих схемах (components) по ссылке не отслеживаются.
/// </summary>
public static class ApiCatalogWriter
{
    public static void Write(string outDir, IEnumerable<ProjectInfo> projects, C4Model model, Diagnostics diag)
    {
        var services = new SortedDictionary<string, List<OpenApiDoc>>(StringComparer.Ordinal);
        foreach (var project in projects.Where(p => p.OpenApiDocs.Count > 0))
        {
            if (!model.ContainerOfProject.TryGetValue(project.FullPath, out var container)) continue;
            var key = $"{container.Parent?.Title} / {container.Title}";
            if (!services.TryGetValue(key, out var docs)) services[key] = docs = [];
            docs.AddRange(project.OpenApiDocs);
        }
        if (services.Count == 0) return;

        var dir = Path.Combine(outDir, "catalog");
        Directory.CreateDirectory(dir);
        var snapshotPath = Path.Combine(dir, "api.snapshot.json");

        // Снимок: сервис → «METHOD path» → хэш операции.
        var current = services.ToDictionary(
            s => s.Key,
            s => s.Value.SelectMany(d => d.Endpoints)
                .GroupBy(e => $"{e.Method} {e.Path}")
                .ToDictionary(g => g.Key, g => g.First().Hash),
            StringComparer.Ordinal);

        if (File.Exists(snapshotPath))
        {
            try
            {
                var previous = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(snapshotPath));
                if (previous is not null) Diff(previous, current, diag);
            }
            catch (JsonException)
            {
                diag.Warnings.Add("catalog/api.snapshot.json повреждён — сравнение API пропущено.");
            }
        }

        File.WriteAllText(snapshotPath, JsonSerializer.Serialize(
            current.ToDictionary(s => s.Key, s => new SortedDictionary<string, string>(s.Value, StringComparer.Ordinal)),
            C4GenConfig.JsonOptions), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "api.md"), RenderMarkdown(services, outDir), new UTF8Encoding(false));
    }

    private static void Diff(Dictionary<string, Dictionary<string, string>> previous, Dictionary<string, Dictionary<string, string>> current, Diagnostics diag)
    {
        foreach (var service in previous.Keys.Union(current.Keys))
        {
            var before = previous.GetValueOrDefault(service) ?? new Dictionary<string, string>();
            var after = current.GetValueOrDefault(service) ?? new Dictionary<string, string>();
            foreach (var added in after.Keys.Except(before.Keys)) Diagnostics.AddTo(diag.ApiChanges, service, "+ " + added);
            foreach (var removed in before.Keys.Except(after.Keys)) Diagnostics.AddTo(diag.ApiChanges, service, "− " + removed);
            foreach (var changed in after.Keys.Intersect(before.Keys).Where(k => before[k] != after[k]))
                Diagnostics.AddTo(diag.ApiChanges, service, "~ " + changed);
        }
    }

    private static string RenderMarkdown(SortedDictionary<string, List<OpenApiDoc>> services, string outDir)
    {
        var sb = new StringBuilder();
        sb.Append("# Каталог API\n\n");
        sb.Append("> Сгенерировано c4gen из openapi-спек сервисов. Не редактируйте — файл перезаписывается.\n\n");

        sb.Append("| Сервис | Спека | Версия | Эндпоинтов |\n|---|---|---|---|\n");
        foreach (var (service, docs) in services)
        foreach (var doc in docs)
            sb.Append($"| {Cell(service)} | {Cell(doc.Title)} | {Cell(doc.Version)} | {doc.Endpoints.Count} |\n");
        sb.Append('\n');

        foreach (var (service, docs) in services)
        {
            sb.Append($"## {service}\n\n");
            foreach (var doc in docs)
            {
                sb.Append($"### {doc.Title}{(string.IsNullOrWhiteSpace(doc.Version) ? "" : " · " + doc.Version)}\n\n");
                sb.Append($"Файл: `{Path.GetRelativePath(outDir, doc.File).Replace('\\', '/')}`\n\n");
                sb.Append("| Метод | Путь | Операция | Тег | Описание |\n|---|---|---|---|---|\n");
                foreach (var e in doc.Endpoints.OrderBy(e => e.Tag ?? "", StringComparer.Ordinal).ThenBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Method, StringComparer.Ordinal))
                    sb.Append($"| {e.Method} | `{Cell(e.Path)}` | {Cell(e.OperationId)} | {Cell(e.Tag)} | {Cell(e.Summary)} |\n");
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    private static string Cell(string? value) =>
        (value ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
