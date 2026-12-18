using System.Text.Json;
using System.Text.Json.Serialization;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Config;

public sealed record RelationKindDef(string Id, string? Title = null, string? Line = null,
    string? Color = null, string? Head = null, string? Technology = null);
public sealed record TagDef(string Id, string? Color = null, string? Description = null);

/// <summary>Оформление рядом с конфигом. Идентификаторы в DSL приводятся так же, как при импорте фрагментов.</summary>
public static class DiagramCatalogs
{
    public const string Relations = "relation-kinds.json", Tags = "tags.json";
    public static IReadOnlyList<string> Colors { get; } =
        ["primary", "secondary", "muted", "slate", "blue", "indigo", "sky", "red", "gray", "green", "amber"];
    public static IReadOnlyList<string> Shapes { get; } =
        ["rectangle", "cylinder", "queue", "storage", "person", "browser", "mobile"];
    public static IReadOnlyList<string> Lines { get; } = ["solid", "dashed", "dotted"];
    public static IReadOnlyList<string> Heads { get; } = ["normal", "onormal", "diamond", "odiamond", "crow", "open", "none"];

    private static readonly JsonSerializerOptions Strict = new(C4GenConfig.JsonOptions)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record RelationsFile(List<RelationKindDef> Kinds);
    private sealed record TagsFile(List<TagDef> Tags);

    private static string FilePath(string dir, string name) => Path.Combine(dir, ".c4gen", "catalogs", name);

    private static T? Read<T>(string dir, string name) where T : class
    {
        var path = FilePath(dir, name);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Strict) ?? throw new JsonException("Ожидается объект.");
        }
        catch (JsonException ex)
        {
            throw new JsonException($"{name} {ex.Path}: {ex.Message}", ex.Path, ex.LineNumber, ex.BytePositionInLine, ex);
        }
    }

    public static List<RelationKindDef> LoadRelations(string dir)
    {
        var file = Read<RelationsFile>(dir, Relations);
        if (file is null) return [];
        ValidateRelations(file.Kinds);
        return file.Kinds;
    }

    public static List<TagDef> LoadTags(string dir)
    {
        var file = Read<TagsFile>(dir, Tags);
        if (file is null) return [];
        ValidateTags(file.Tags);
        return file.Tags;
    }

    private static void Check(string path, string? value, IReadOnlyList<string> options)
    {
        if (value is not null && !options.Contains(value))
            throw new JsonException($"{path}: «{value}» — ожидается {string.Join(", ", options)}.");
    }

    private static void Validate<T>(string path, List<T>? rows, Func<T,string> id, Action<T,string> check,
        IEnumerable<string>? reserved = null)
    {
        if (rows is null) throw new JsonException($"{path}: ожидается массив.");
        var ids = new HashSet<string>(reserved ?? [], StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Count; i++)
        {
            var key = rows[i] is null ? null : id(rows[i]);
            if (string.IsNullOrWhiteSpace(key) || !key.Any(char.IsAsciiLetterOrDigit)
                || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                throw new JsonException($"{path}[{i}].id: нужны латинские буквы или цифры, допустимы «_» и «-».");
            if (!ids.Add(Ids.ToId(key))) throw new JsonException($"{path}[{i}].id: повтор «{key}» в LikeC4.");
            check(rows[i], $"{path}[{i}]");
        }
    }

    public static void ValidateResources(List<ResourceKindDef> rows) =>
        Validate("resource-kinds.json $.kinds", rows, x => x.Id, (x,p) =>
        {
            Check(p + ".shape", x.Shape, Shapes);
            Check(p + ".color", x.Color, Colors);
        }, ResourceKinds.BuiltIn.Select(x => x.Id).Concat(["system", "external_system", "component", "container", "libraries", "library"]));

    public static void ValidateRelations(List<RelationKindDef> rows) =>
        Validate("relation-kinds.json $.kinds", rows, x => x.Id, (x,p) =>
        {
            Check(p + ".line", x.Line, Lines);
            Check(p + ".color", x.Color, Colors);
            Check(p + ".head", x.Head, Heads);
        });

    public static void ValidateTags(List<TagDef> rows) =>
        Validate("tags.json $.tags", rows, x => x.Id, (x,p) => Check(p + ".color", x.Color, Colors));

    public static void SaveRelations(string dir, List<RelationKindDef> rows)
    {
        ValidateRelations(rows);
        Write(dir, Relations, new RelationsFile(rows), rows.Count);
    }

    public static void SaveTags(string dir, List<TagDef> rows)
    {
        ValidateTags(rows);
        Write(dir, Tags, new TagsFile(rows), rows.Count);
    }

    private static void Write<T>(string dir, string name, T file, int count)
    {
        var path = FilePath(dir, name);
        if (count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(file, C4GenConfig.JsonOptions));
    }
}
