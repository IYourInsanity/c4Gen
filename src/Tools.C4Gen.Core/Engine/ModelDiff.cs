using System.Globalization;
using System.Text;
using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Engine;

// ===================================================================== снимки

public sealed record SnapshotElement(string Fqn, string Kind, string Title, string? Technology, string? Project);
public sealed record SnapshotRelation(string Source, string Target, string? Kind, string Title, bool Inferred);

/// <summary>Состояние модели после запуска: элементы, связи и сгенерированные .c4 (для построчной разницы).</summary>
public sealed class ModelSnapshot
{
    public string Id { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>null — старый снимок, пустая строка — запуск без приоритета.</summary>
    public string? Environment { get; set; }
    public List<SnapshotElement> Elements { get; set; } = [];
    public List<SnapshotRelation> Relations { get; set; } = [];
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
}

public sealed record SnapshotInfo(string Id, DateTimeOffset CreatedAt, bool IsBase, int Elements, int Relations, string? Environment = null);

/// <summary>
/// &lt;out&gt;/.c4gen/snapshots: снимок на каждый запуск, который что-то изменил (последние 20 + база).
/// База — закреплённая точка сравнения (например, состояние на момент ADR); по умолчанию сравнение с предыдущим.
/// </summary>
public static class SnapshotStore
{
    public const int Keep = 20;

    private static string Folder(string outDir) => Path.Combine(outDir, ".c4gen", "snapshots");
    private static string BaseFile(string outDir) => Path.Combine(Folder(outDir), "base.txt");

    public static ModelSnapshot Create(C4Model model, IEnumerable<GeneratedFile> files, string? environment = null) => new()
    {
        Id = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
        CreatedAt = DateTimeOffset.Now,
        Environment = string.IsNullOrWhiteSpace(environment) ? "" : environment,
        Elements = model.AllElements()
            .Select(e => new SnapshotElement(e.Fqn, e.Kind, e.Title, e.Technology, e.Metadata.GetValueOrDefault("project")))
            .OrderBy(e => e.Fqn, StringComparer.Ordinal).ToList(),
        Relations = model.Relations
            .Select(r => new SnapshotRelation(r.Source, r.Target, r.Kind, r.Title, r.Inferred))
            .OrderBy(r => r.Source, StringComparer.Ordinal).ThenBy(r => r.Target, StringComparer.Ordinal).ToList(),
        Files = files.ToDictionary(f => f.RelativePath.Replace('\\', '/'), f => f.Content, StringComparer.Ordinal),
    };

    /// <summary>Сохранить, если модель отличается от последнего снимка. Возвращает id сохранённого (или последнего).</summary>
    public static string? Save(string outDir, ModelSnapshot snapshot)
    {
        try
        {
            var latest = List(outDir).FirstOrDefault();
            if (latest is not null && Load(outDir, latest.Id) is { } previous && SameModel(previous, snapshot)) return latest.Id;

            Directory.CreateDirectory(Folder(outDir));
            var id = snapshot.Id;
            for (var i = 2; File.Exists(PathOf(outDir, id)); i++) id = $"{snapshot.Id}-{i}";
            snapshot.Id = id;
            File.WriteAllText(PathOf(outDir, id), JsonSerializer.Serialize(snapshot, C4GenConfig.JsonOptions), new UTF8Encoding(false));
            if (GetBase(outDir) is null) SetBase(outDir, id); // первый снимок — база по умолчанию
            Prune(outDir);
            return id;
        }
        catch (IOException)
        {
            return null; // снимки не обязательны
        }
    }

    private static bool SameModel(ModelSnapshot a, ModelSnapshot b) =>
        a.Environment == b.Environment &&
        a.Files.Count == b.Files.Count && a.Files.All(f => b.Files.TryGetValue(f.Key, out var other) && other == f.Value);

    private static string PathOf(string outDir, string id) => Path.Combine(Folder(outDir), id + ".json");

    public static List<SnapshotInfo> List(string outDir)
    {
        var folder = Folder(outDir);
        if (!Directory.Exists(folder)) return [];
        var baseId = GetBase(outDir);
        var result = new List<SnapshotInfo>();
        foreach (var file in Directory.GetFiles(folder, "*.json"))
        {
            var snapshot = Load(outDir, Path.GetFileNameWithoutExtension(file));
            if (snapshot is null) continue;
            result.Add(new SnapshotInfo(snapshot.Id, snapshot.CreatedAt, snapshot.Id == baseId, snapshot.Elements.Count, snapshot.Relations.Count, snapshot.Environment));
        }
        return result.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public static ModelSnapshot? Load(string outDir, string id)
    {
        try
        {
            var path = PathOf(outDir, id);
            return File.Exists(path) ? JsonSerializer.Deserialize<ModelSnapshot>(File.ReadAllText(path), C4GenConfig.JsonOptions) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public static string? GetBase(string outDir) =>
        File.Exists(BaseFile(outDir)) ? File.ReadAllText(BaseFile(outDir)).Trim() is { Length: > 0 } id ? id : null : null;

    public static void SetBase(string outDir, string id)
    {
        Directory.CreateDirectory(Folder(outDir));
        File.WriteAllText(BaseFile(outDir), id);
    }

    private static void Prune(string outDir)
    {
        var baseId = GetBase(outDir);
        foreach (var old in List(outDir).Skip(Keep).Where(s => s.Id != baseId))
            File.Delete(PathOf(outDir, old.Id));
    }
}

// ===================================================================== разница

public enum ChangeKind { Added, Removed, Changed, Renamed }

public sealed record ElementChange(ChangeKind Kind, string Fqn, string Title, string Detail);
public sealed record RelationChange(ChangeKind Kind, string Source, string Target, string? RelationKind, string Title, string Detail);
public sealed record DiffLine(char Op, string Text);
public sealed record FileChange(ChangeKind Kind, string Path, int Added, int Removed, IReadOnlyList<DiffLine> Lines);

public sealed class ModelDiffResult
{
    public required string From { get; init; }
    public required string To { get; init; }
    public List<ElementChange> Elements { get; } = [];
    public List<RelationChange> Relations { get; } = [];
    public List<FileChange> Files { get; } = [];
    public int ConfirmedGuesses => Relations.Count(r => r.Kind == ChangeKind.Changed && r.Detail.StartsWith("подтверждено", StringComparison.Ordinal));
    public bool IsEmpty => Elements.Count == 0 && Relations.Count == 0 && Files.Count == 0;
}

/// <summary>Сравнение двух снимков: элементы (переименование — по тому же проекту), связи, построчно .c4.</summary>
public static class ModelDiff
{
    public static ModelDiffResult Compare(ModelSnapshot from, ModelSnapshot to)
    {
        var result = new ModelDiffResult { From = from.Id, To = to.Id };

        // ---- элементы; переименование = тот же проект под другим fqn
        var oldByFqn = from.Elements.ToDictionary(e => e.Fqn, StringComparer.Ordinal);
        var newByFqn = to.Elements.ToDictionary(e => e.Fqn, StringComparer.Ordinal);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var removed in from.Elements.Where(e => !newByFqn.ContainsKey(e.Fqn) && e.Project is not null))
        {
            var moved = to.Elements.FirstOrDefault(e => !oldByFqn.ContainsKey(e.Fqn) && e.Project == removed.Project && e.Kind == removed.Kind);
            if (moved is not null) renames[removed.Fqn] = moved.Fqn;
        }

        foreach (var (oldFqn, newFqn) in renames)
            result.Elements.Add(new ElementChange(ChangeKind.Renamed, newFqn, newByFqn[newFqn].Title, $"было {oldFqn}"));
        foreach (var e in to.Elements.Where(e => !oldByFqn.ContainsKey(e.Fqn) && !renames.ContainsValue(e.Fqn)))
            result.Elements.Add(new ElementChange(ChangeKind.Added, e.Fqn, e.Title, Describe(e)));
        foreach (var e in from.Elements.Where(e => !newByFqn.ContainsKey(e.Fqn) && !renames.ContainsKey(e.Fqn)))
            result.Elements.Add(new ElementChange(ChangeKind.Removed, e.Fqn, e.Title, Describe(e)));
        foreach (var e in to.Elements.Where(e => oldByFqn.ContainsKey(e.Fqn)))
        {
            var old = oldByFqn[e.Fqn];
            if (old.Title != e.Title) result.Elements.Add(new ElementChange(ChangeKind.Changed, e.Fqn, e.Title, $"заголовок: «{old.Title}» → «{e.Title}»"));
            else if (old.Technology != e.Technology) result.Elements.Add(new ElementChange(ChangeKind.Changed, e.Fqn, e.Title, $"технология: {old.Technology} → {e.Technology}"));
        }

        // ---- связи (старые fqn переводим через переименования)
        string Map(string fqn)
        {
            foreach (var (oldFqn, newFqn) in renames)
                if (fqn == oldFqn || fqn.StartsWith(oldFqn + ".", StringComparison.Ordinal)) return newFqn + fqn[oldFqn.Length..];
            return fqn;
        }
        static string Key(string s, string t, string? k) => $"{s}|{t}|{k}";
        var oldRel = from.Relations.GroupBy(r => Key(Map(r.Source), Map(r.Target), r.Kind)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var newRel = to.Relations.GroupBy(r => Key(r.Source, r.Target, r.Kind)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var (key, r) in newRel)
        {
            if (!oldRel.TryGetValue(key, out var old))
                result.Relations.Add(new RelationChange(ChangeKind.Added, r.Source, r.Target, r.Kind, r.Title, r.Inferred ? "по догадке" : ""));
            else if (old.Inferred && !r.Inferred)
                result.Relations.Add(new RelationChange(ChangeKind.Changed, r.Source, r.Target, r.Kind, r.Title, "подтверждено (было #inferred)"));
            else if (old.Title != r.Title)
                result.Relations.Add(new RelationChange(ChangeKind.Changed, r.Source, r.Target, r.Kind, r.Title, $"подпись: «{old.Title}»"));
        }
        foreach (var (key, r) in oldRel.Where(x => !newRel.ContainsKey(x.Key)))
            result.Relations.Add(new RelationChange(ChangeKind.Removed, Map(r.Source), Map(r.Target), r.Kind, r.Title, ""));

        // ---- файлы
        foreach (var path in from.Files.Keys.Union(to.Files.Keys).Order(StringComparer.Ordinal))
        {
            var hadOld = from.Files.TryGetValue(path, out var oldText);
            var hasNew = to.Files.TryGetValue(path, out var newText);
            if (hadOld && hasNew && oldText == newText) continue;
            var lines = LineDiff(hadOld ? oldText! : "", hasNew ? newText! : "");
            result.Files.Add(new FileChange(!hadOld ? ChangeKind.Added : !hasNew ? ChangeKind.Removed : ChangeKind.Changed, path,
                lines.Count(l => l.Op == '+'), lines.Count(l => l.Op == '-'), Context(lines, 3)));
        }
        return result;
    }

    private static string Describe(SnapshotElement e) => e.Technology is { Length: > 0 } t ? $"{e.Kind} · {t}" : e.Kind;

    /// <summary>Построчная разница (LCS). Файлы модели небольшие — квадратичной памяти хватает; большие режем до заголовка.</summary>
    public static List<DiffLine> LineDiff(string oldText, string newText)
    {
        var a = Split(oldText);
        var b = Split(newText);
        if ((long)a.Length * b.Length > 25_000_000)
            return [new DiffLine('~', $"Файл слишком большой для построчного сравнения ({a.Length} → {b.Length} строк).")];

        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        for (var j = b.Length - 1; j >= 0; j--)
            lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var result = new List<DiffLine>();
        int x = 0, y = 0;
        while (x < a.Length && y < b.Length)
        {
            if (a[x] == b[y])
            {
                result.Add(new DiffLine(' ', a[x]));
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) result.Add(new DiffLine('-', a[x++]));
            else result.Add(new DiffLine('+', b[y++]));
        }
        while (x < a.Length) result.Add(new DiffLine('-', a[x++]));
        while (y < b.Length) result.Add(new DiffLine('+', b[y++]));
        return result;
    }

    private static string[] Split(string text) => text.Length == 0 ? [] : text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    /// <summary>Только изменённые строки и по <paramref name="context"/> строк вокруг; пропуски — строкой «…».</summary>
    private static List<DiffLine> Context(List<DiffLine> lines, int context)
    {
        var keep = new bool[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Op == ' ') continue;
            for (var k = Math.Max(0, i - context); k <= Math.Min(lines.Count - 1, i + context); k++) keep[k] = true;
        }
        var result = new List<DiffLine>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (keep[i]) result.Add(lines[i]);
            else if (i > 0 && keep[i - 1]) result.Add(new DiffLine('~', "…"));
        }
        return result;
    }

    /// <summary>Markdown для ADR (Obsidian) или описания PR.</summary>
    public static string ToMarkdown(ModelDiffResult diff)
    {
        var sb = new StringBuilder();
        sb.Append($"## Изменения C4-модели: {diff.From} → {diff.To}\n\n");
        if (diff.IsEmpty)
        {
            sb.Append("Изменений нет.\n");
            return sb.ToString();
        }

        static string Sign(ChangeKind k) => k switch { ChangeKind.Added => "➕", ChangeKind.Removed => "➖", ChangeKind.Renamed => "✏️", _ => "🔄" };
        if (diff.Elements.Count > 0)
        {
            sb.Append("### Элементы\n\n");
            foreach (var e in diff.Elements.OrderBy(e => e.Kind).ThenBy(e => e.Fqn, StringComparer.Ordinal))
                sb.Append($"- {Sign(e.Kind)} `{e.Fqn}` — {e.Title}{(e.Detail.Length > 0 ? $" ({e.Detail})" : "")}\n");
            sb.Append('\n');
        }
        if (diff.Relations.Count > 0)
        {
            sb.Append("### Связи\n\n");
            foreach (var r in diff.Relations.OrderBy(r => r.Kind).ThenBy(r => r.Source, StringComparer.Ordinal))
                sb.Append($"- {Sign(r.Kind)} `{r.Source}` -[{r.RelationKind ?? "depends"}]-> `{r.Target}` «{r.Title}»{(r.Detail.Length > 0 ? $" — {r.Detail}" : "")}\n");
            sb.Append('\n');
        }
        if (diff.Files.Count > 0)
        {
            sb.Append("### Файлы модели\n\n");
            foreach (var f in diff.Files) sb.Append($"- `{f.Path}` +{f.Added} −{f.Removed}\n");
        }
        return sb.ToString();
    }
}
