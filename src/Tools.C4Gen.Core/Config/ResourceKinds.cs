using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tools.C4Gen.Config;

/// <summary>
/// Вид ресурса из справочника. Встроенные виды задают поведение (база — своя копия у сервиса, брокер — события,
/// IdP — токены, актор — человек); свой вид опирается на встроенный (base) и отличается названием и оформлением на схеме.
/// </summary>
public sealed class ResourceKindDef
{
    [Description("Идентификатор вида — его пишут в elements[].kind.")]
    public string Id { get; set; } = "";

    [Description("Название для людей.")]
    public string Title { get; set; } = "";

    [Description("Встроенный вид, чьё поведение и форму на схеме берёт этот вид: database, cache, queue, search, storage, identity, external, actor.")]
    public string Base { get; set; } = "external";

    public string? Shape { get; set; }
    public string? Color { get; set; }

    [Description("Описание.")]
    public string? Description { get; set; }

    /// <summary>Встроенный вид: не редактируется и не пишется в файл справочника.</summary>
    [JsonIgnore]
    public bool BuiltIn { get; init; }
}

/// <summary>
/// Справочник видов ресурсов: встроенные виды плюс свои из .c4gen/catalogs/resource-kinds.json рядом с c4gen.json.
/// Файл в репозитории: справочник влияет на модель, поэтому он общий для Desktop, CLI и CI.
/// </summary>
public static class ResourceKinds
{
    public const string FileName = "resource-kinds.json";
    public static string PathOf(string configDir) => Path.Combine(configDir, ".c4gen", "catalogs", FileName);

    public static IReadOnlyList<ResourceKindDef> BuiltIn { get; } =
    [
        new() { Id = "database", Title = "База данных", Base = "database", BuiltIn = true, Description = "По умолчанию — своя копия у каждого сервиса (scope perService)." },
        new() { Id = "cache", Title = "Кэш", Base = "cache", BuiltIn = true },
        new() { Id = "queue", Title = "Брокер сообщений", Base = "queue", BuiltIn = true, Description = "Через него идут события между сервисами." },
        new() { Id = "search", Title = "Поиск", Base = "search", BuiltIn = true },
        new() { Id = "storage", Title = "Файловое хранилище", Base = "storage", BuiltIn = true },
        new() { Id = "identity", Title = "Провайдер удостоверений", Base = "identity", BuiltIn = true, Description = "IdP: сервисы получают у него токены." },
        new() { Id = "external", Title = "Внешняя система", Base = "external", BuiltIn = true, Description = "За границей системы; видна на уровне 1." },
        new() { Id = "actor", Title = "Актор", Base = "actor", BuiltIn = true, Description = "Человек или роль." },
    ];

    internal sealed class FileModel
    {
        public required List<ResourceKindDef> Kinds { get; set; }
    }

    /// <summary>Встроенные + свои из файла (без файла — встроенные; при ошибке чтения без получателя предупреждений прерываем загрузку).</summary>
    public static List<ResourceKindDef> Load(string? configDir, List<string>? warnings = null)
    {
        var result = BuiltIn.ToList();
        if (string.IsNullOrWhiteSpace(configDir)) return result;
        var path = PathOf(configDir);
        if (!File.Exists(path)) return result;
        try
        {
            var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path),
                new JsonSerializerOptions(C4GenConfig.JsonOptions) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
            if (model?.Kinds is null) throw new JsonException("Ожидается массив $.kinds.");
            DiagramCatalogs.ValidateResources(model.Kinds);
            foreach (var kind in model.Kinds)
            {
                if (!BuiltIn.Any(b => string.Equals(b.Id, kind.Base, StringComparison.OrdinalIgnoreCase)))
                {
                    warnings?.Add($"{FileName}: у вида «{kind.Id}» base «{kind.Base}» — ожидается встроенный вид, считаю external.");
                    kind.Base = "external";
                }
                if (string.IsNullOrWhiteSpace(kind.Title)) kind.Title = kind.Id;
                result.Add(kind);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            if (warnings is null) throw new JsonException($"{FileName}: {ex.Message}", ex);
            warnings.Add($"{FileName} не прочитан: {ex.Message}");
        }
        return result;
    }

    /// <summary>Записать свои виды (встроенные не пишутся). Пустой список — файл удаляется.</summary>
    public static void Save(string configDir, IEnumerable<ResourceKindDef> kinds)
    {
        var own = kinds.Where(k => !k.BuiltIn).ToList();
        DiagramCatalogs.ValidateResources(own);
        var path = PathOf(configDir);
        if (own.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new FileModel { Kinds = own }, C4GenConfig.JsonOptions), new System.Text.UTF8Encoding(false));
    }

    /// <summary>Встроенный вид, на который опирается вид <paramref name="kind"/> (свой → его base); неизвестный — null.</summary>
    public static string? BaseOf(string? kind, IEnumerable<ResourceKindDef>? catalog)
    {
        if (string.IsNullOrWhiteSpace(kind)) return null;
        var def = (catalog ?? BuiltIn).FirstOrDefault(k => string.Equals(k.Id, kind.Trim(), StringComparison.OrdinalIgnoreCase));
        return def?.Base;
    }
}
