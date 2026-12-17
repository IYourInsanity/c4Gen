using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Config;

/// <summary>Место в c4gen.json не в формате c4gen: путь, строка, что не так, подсказка и замена по подсказке (если она однозначна).</summary>
public sealed record ConfigProblem(string Path, string Message, string? Hint = null)
{
    /// <summary>Строка в файле (с 1); null — не нашлась.</summary>
    public int? Line { get; init; }

    /// <summary>Группа для сводки: способ (address, route…), имя поля или «тип».</summary>
    public string Group { get; init; } = "";

    /// <summary>Замена по подсказке; null — поправить руками.</summary>
    public ConfigFix? Fix { get; init; }

    /// <summary>Ошибка или предупреждение (0.7.7). У проверки формата — всегда ошибка.</summary>
    public ConfigLevel Level { get; init; } = ConfigLevel.Error;

    /// <summary>Код правила проверки ссылок (<see cref="ConfigLinks"/>); у проверки формата пуст.</summary>
    public string Rule { get; init; } = "";

    /// <summary>Похожие id по расстоянию правки (0.7.7): что, возможно, имелось в виду; пусто — похожих нет.</summary>
    public IReadOnlyList<string> Similar { get; init; } = [];

    /// <summary>Путь без «$.» и строка: «elements[7].find[1] · строка 84».</summary>
    public string Place => ConfigFormat.ShortPath(Path) + (Line is { } line ? $" · строка {line}" : "");

    /// <summary>Что не так и подсказка одной строкой.</summary>
    public string Text => Hint is null ? Message : Message + " " + Hint;
}

/// <summary>Уровень места в проверке c4gen.json: ошибка — генерация нарисует не то; предупреждение — работает, но хрупко или лишнее.</summary>
public enum ConfigLevel
{
    Error,
    Warning,
}

public enum ConfigFixKind
{
    /// <summary>Значение по пути заменить новым.</summary>
    Replace,
    /// <summary>Элемент массива по пути убрать.</summary>
    Remove,
    /// <summary>Поле по пути переименовать (опечатка).</summary>
    Rename,
}

/// <summary>Замена по подсказке: «было → станет» для диалога и CLI; применяет <see cref="ConfigFormat.Apply"/> только по подтверждению.</summary>
public sealed record ConfigFix(ConfigFixKind Kind, string Before, string After)
{
    /// <summary>Новое значение (<see cref="ConfigFixKind.Replace"/>).</summary>
    internal JsonNode? Value { get; init; }

    /// <summary>Новое имя поля (<see cref="ConfigFixKind.Rename"/>).</summary>
    internal string? Name { get; init; }
}

/// <summary>Итог проверки c4gen.json: все места не в формате (а не первое, как при загрузке) и заметки загрузки.</summary>
public sealed class ConfigCheck
{
    public IReadOnlyList<ConfigProblem> Problems { get; init; } = [];

    /// <summary>Заметки загрузки (то, что не мешает, но не разобрано) — только если мест нет.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public bool Ok => Problems.Count == 0;

    /// <summary>Сколько мест можно заменить по подсказке.</summary>
    public int Fixable => Problems.Count(p => p.Fix is not null);

    /// <summary>«address 8, route 2, type 1» — группы по убыванию.</summary>
    public string Groups => string.Join(", ", Problems.GroupBy(p => p.Group)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
        .Select(g => $"{g.Key} {g.Count()}"));

    /// <summary>Строка плашки: сколько мест, какие, первое.</summary>
    public string Summary()
    {
        if (Ok) return "c4gen.json в формате c4gen.";
        var first = Problems[0];
        if (Problems.Count == 1) return $"c4gen.json не загрузился: {first.Place} — {first.Message}";
        return $"c4gen.json не загрузился: {Problems.Count} {ConfigFormat.Places(Problems.Count)} не в формате c4gen ({Groups}). " +
               $"Первое: {first.Place} — {first.Message}";
    }

    /// <summary>Вывод c4gen check-config: каждое место — что не так, подсказка, «было → станет».</summary>
    public string ToText(string file)
    {
        var sb = new StringBuilder();
        if (Ok)
        {
            sb.AppendLine($"{file}: в формате c4gen, ошибок нет.");
            foreach (var note in Notes) sb.AppendLine($"  заметка: {note}");
            return sb.ToString();
        }
        sb.Append($"{file}: {Problems.Count} {ConfigFormat.Places(Problems.Count)} не в формате c4gen ({Groups})");
        sb.AppendLine(Fixable > 0 ? $"; замена по подсказке — у {Fixable}." : ".");
        foreach (var p in Problems)
        {
            sb.AppendLine();
            sb.AppendLine($"  {p.Place}");
            sb.AppendLine($"    {p.Message}");
            if (p.Hint is not null) sb.AppendLine($"    {p.Hint}");
            if (p.Fix is { } fix)
            {
                sb.AppendLine($"    было:   {fix.Before}");
                sb.AppendLine($"    станет: {fix.After}");
            }
        }
        sb.AppendLine();
        sb.AppendLine(Fixable > 0
            ? "Заменить с подтверждением: Desktop → «Настройки» → «Заменить по подсказкам…». Места без замены — руками по c4gen.example.jsonc."
            : "Поправьте руками по c4gen.example.jsonc и справке.");
        return sb.ToString();
    }
}

/// <summary>
/// Проверка формата c4gen.json всеми местами сразу (0.7.29). Загрузка (<see cref="C4GenConfig.Parse"/>) по-прежнему строгая и
/// останавливается на первом месте; здесь файл обходится по классам конфига целиком: неизвестные и старые поля, не тот вид
/// значения (объект вместо списка…), способы поиска. Для однозначных подсказок — замена «было → станет»; применяется
/// только <see cref="Apply"/> по выбору пользователя. Тихого перевода форматов нет (решение v40).
/// </summary>
public static class ConfigFormat
{
    private static readonly JsonDocumentOptions DocumentOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions ValueOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Все места не в формате. baseDirectory — папка c4gen.json (для итоговой строгой загрузки).</summary>
    public static ConfigCheck Check(string json, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(json)) json = "{}";
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, DocumentOptions);
        }
        catch (JsonException ex)
        {
            return new ConfigCheck
            {
                Problems = [new ConfigProblem("$", "JSON не разбирается: " + ex.Message, "Поправьте синтаксис (скобки, запятые, кавычки).")
                    { Line = ex.LineNumber is { } l ? (int)l + 1 : null, Group = "JSON" }],
            };
        }

        var problems = new List<ConfigProblem>();
        using (doc) new Walker(problems).Walk(doc.RootElement, typeof(C4GenConfig), "$", null, null);

        var notes = new List<string>();
        if (problems.Count == 0)
        {
            // всё, что обход не знает (и на будущее), ловит сама загрузка
            try
            {
                notes.AddRange(C4GenConfig.Parse(json, baseDirectory).LoadNotes);
            }
            catch (JsonException ex)
            {
                problems.Add(new ConfigProblem(string.IsNullOrEmpty(ex.Path) ? "$" : ex.Path, ex.Message) { Group = "формат" });
            }
        }

        var spans = JsonSpans.Index(Encoding.UTF8.GetBytes(json));
        return new ConfigCheck
        {
            Problems = problems.Select(p => p with { Line = spans.TryGetValue(p.Path, out var s) ? s.Line : p.Line }).ToList(),
            Notes = notes,
        };
    }

    /// <summary>
    /// Применить замены выбранных мест к тексту файла. Меняются только эти места — комментарии и остальной текст остаются;
    /// место внутри другой заменяемой части пропускается. Возвращает текст и сколько мест заменено.
    /// </summary>
    public static (string Json, int Applied) Apply(string json, IEnumerable<ConfigProblem> chosen)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var spans = JsonSpans.Index(bytes);
        var edits = new List<(int Start, int End, string Text)>();
        foreach (var problem in chosen)
        {
            if (problem.Fix is not { } fix || !spans.TryGetValue(problem.Path, out var span)) continue;
            switch (fix.Kind)
            {
                case ConfigFixKind.Replace:
                    edits.Add((span.Start, span.End, Compact(fix.Value)));
                    break;
                case ConfigFixKind.Rename when span.NameStart >= 0 && fix.Name is { Length: > 0 } name:
                    edits.Add((span.NameStart, span.NameEnd, Quote(name)));
                    break;
                case ConfigFixKind.Remove:
                    var (start, end) = RemovalRange(bytes, span.Start, span.End);
                    edits.Add((start, end, ""));
                    break;
            }
        }

        var output = new List<byte>(bytes.Length);
        var position = 0;
        var applied = 0;
        foreach (var edit in edits.OrderBy(e => e.Start).ThenByDescending(e => e.End))
        {
            if (edit.Start < position) continue;   // внутри уже заменённого
            output.AddRange(bytes.AsSpan(position, edit.Start - position).ToArray());
            output.AddRange(Encoding.UTF8.GetBytes(edit.Text));
            position = edit.End;
            applied++;
        }
        output.AddRange(bytes.AsSpan(position).ToArray());
        return (Encoding.UTF8.GetString(output.ToArray()), applied);
    }

    /// <summary>Убрать элемент массива: с запятой после него и, если он один на строке, — со всей строкой.</summary>
    private static (int Start, int End) RemovalRange(byte[] bytes, int start, int end)
    {
        var next = SkipBlank(bytes, end);
        if (next < bytes.Length && bytes[next] == (byte)',') end = next + 1;
        // последний элемент: запятая перед ним остаётся висячей — это допустимо (AllowTrailingCommas)

        var lineStart = start;
        while (lineStart > 0 && IsSpace(bytes[lineStart - 1])) lineStart--;
        var lineEnd = end;
        while (lineEnd < bytes.Length && (IsSpace(bytes[lineEnd]) || bytes[lineEnd] == '\r')) lineEnd++;
        var aloneOnLine = (lineStart == 0 || bytes[lineStart - 1] == (byte)'\n') && (lineEnd == bytes.Length || bytes[lineEnd] == (byte)'\n');
        return aloneOnLine ? (lineStart, Math.Min(lineEnd + 1, bytes.Length)) : (start, end);
    }

    private static bool IsSpace(byte b) => b == ' ' || b == '\t';

    /// <summary>Пропустить пробелы и комментарии.</summary>
    private static int SkipBlank(byte[] bytes, int i)
    {
        while (i < bytes.Length)
        {
            if (IsSpace(bytes[i]) || bytes[i] == '\r' || bytes[i] == '\n')
            {
                i++;
                continue;
            }
            if (bytes[i] == (byte)'/' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'/')
            {
                while (i < bytes.Length && bytes[i] != (byte)'\n') i++;
                continue;
            }
            if (bytes[i] == (byte)'/' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'*')
            {
                var close = bytes.AsSpan(i + 2).IndexOf("*/"u8);
                i = close < 0 ? bytes.Length : i + 2 + close + 2;
                continue;
            }
            break;
        }
        return i;
    }

    // ------------------------------------------------------------------ пути и вывод

    private static readonly Regex SimpleName = new(@"^[A-Za-z_$][A-Za-z0-9_$\-]*$", RegexOptions.Compiled);

    /// <summary>Путь к полю: $.elements[0].find, $.analyzers['my analyzer'].</summary>
    internal static string Child(string path, string name) =>
        SimpleName.IsMatch(name) ? $"{path}.{name}" : $"{path}['{name.Replace("'", "\\'")}']";

    /// <summary>Путь без «$.» для сообщений.</summary>
    internal static string ShortPath(string path) => path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path;

    internal static string Places(int n) => (n % 100 is >= 11 and <= 14 ? 5 : n % 10) switch
    {
        1 => "место",
        2 or 3 or 4 => "места",
        _ => "мест",
    };

    /// <summary>Значение одной строкой: { "by": "section", "path": "**" }.</summary>
    internal static string Compact(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject { Count: 0 } => "{}",
        JsonObject obj => "{ " + string.Join(", ", obj.Select(p => Quote(p.Key) + ": " + Compact(p.Value))) + " }",
        JsonArray { Count: 0 } => "[]",
        JsonArray array => "[ " + string.Join(", ", array.Select(x => Compact(x))) + " ]",
        _ => node.ToJsonString(ValueOptions),
    };

    private static string Quote(string text) => JsonSerializer.Serialize(text, ValueOptions);

    private static string Compact(JsonElement element)
    {
        try
        {
            return Compact(JsonNode.Parse(element.GetRawText(), null, DocumentOptions));
        }
        catch (JsonException)
        {
            return element.GetRawText();
        }
    }

    // ------------------------------------------------------------------ обход

    /// <summary>Обход JSON по классам конфига: те же имена и виды значений, что у строгой загрузки.</summary>
    private sealed class Walker(List<ConfigProblem> problems)
    {
        public void Walk(JsonElement el, Type type, string path, Type? owner, string? name)
        {
            var nullable = Nullable.GetUnderlyingType(type);
            var t = nullable ?? type;

            if (t == typeof(JsonObject))
            {
                if (el.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) Mismatch(el, t, path, owner, name);
                return;
            }
            if (typeof(JsonNode).IsAssignableFrom(t) || t == typeof(JsonElement) || t == typeof(object)) return;
            if (el.ValueKind == JsonValueKind.Null)
            {
                if (t.IsValueType && nullable is null) Mismatch(el, t, path, owner, name);
                return;
            }
            if (t == typeof(string))
            {
                if (el.ValueKind != JsonValueKind.String) Mismatch(el, t, path, owner, name);
                return;
            }
            if (t == typeof(bool))
            {
                if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) Mismatch(el, t, path, owner, name);
                return;
            }
            if (t.IsPrimitive || t == typeof(decimal))
            {
                if (el.ValueKind != JsonValueKind.Number) Mismatch(el, t, path, owner, name);
                return;
            }
            if (t.IsEnum)
            {
                if (el.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) Mismatch(el, t, path, owner, name);
                return;
            }
            if (DictionaryValue(t) is { } valueType)
            {
                if (el.ValueKind != JsonValueKind.Object)
                {
                    Mismatch(el, t, path, owner, name);
                    return;
                }
                foreach (var property in el.EnumerateObject()) Walk(property.Value, valueType, Child(path, property.Name), t, null);
                return;
            }
            if (ListItem(t) is { } itemType)
            {
                if (el.ValueKind != JsonValueKind.Array)
                {
                    Mismatch(el, t, path, owner, name);
                    return;
                }
                var i = 0;
                foreach (var item in el.EnumerateArray()) Walk(item, itemType, $"{path}[{i++}]", t, null);
                return;
            }

            if (el.ValueKind != JsonValueKind.Object)
            {
                Mismatch(el, t, path, owner, name);
                return;
            }
            var members = Members(t);
            foreach (var property in el.EnumerateObject())
            {
                var child = Child(path, property.Name);
                if (members.TryGetValue(property.Name, out var member)) Walk(property.Value, member.PropertyType, child, t, member.Name);
                else problems.Add(Unknown(t, property.Name, child, members.Keys));
            }
            if (t == typeof(ResourceFind)) CheckFind(el, path);
        }

        private void CheckFind(JsonElement el, string path)
        {
            string? by = ResourceFind.Project, value = null, findPath = null;
            var deep = false;
            foreach (var property in el.EnumerateObject())
            {
                var key = property.Name.ToLowerInvariant();
                var v = property.Value;
                switch (key)
                {
                    case "by" when v.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                        by = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                        break;
                    case "value" when v.ValueKind == JsonValueKind.String:
                        value = v.GetString();
                        break;
                    case "path" when v.ValueKind == JsonValueKind.String:
                        findPath = v.GetString();
                        break;
                    case "deep" when v.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        deep = v.GetBoolean();
                        break;
                    case "by" or "value" or "path" or "deep":
                        return;   // не тот вид значения — уже в списке
                }
            }
            if (ResourceFind.Check(by, value, findPath, deep) is not { } issue) return;
            ConfigFix? fix = null;
            if (issue.Remove) fix = new ConfigFix(ConfigFixKind.Remove, Compact(el), "(убрать способ)");
            else if (issue.Replacement is { } replacement)
                fix = new ConfigFix(ConfigFixKind.Replace, Compact(el), Compact(replacement)) { Value = replacement };
            problems.Add(new ConfigProblem(path, issue.Message, issue.Hint) { Group = issue.Group, Fix = fix });
        }

        private void Mismatch(JsonElement el, Type expected, string path, Type? owner, string? name)
        {
            var problem = new ConfigProblem(path, $"здесь ожидается {Describe(expected)}, а в файле {Describe(el.ValueKind)}.") { Group = "тип" };
            // старые формы разделов: подсказка, а замена — только там, где она однозначна
            if (owner == typeof(C4GenConfig) && name == nameof(C4GenConfig.Sources) && el.ValueKind == JsonValueKind.Object)
                problem = problem with
                {
                    Group = "sources",
                    Message = "sources теперь список источников, а не объект.",
                    Hint = "[ { \"analyzer\": \"dotnet\", \"path\": \"A.slnx\", \"system\": \"internal\" } ] — по источнику на солюшен, пакет, папку (с v36).",
                };
            else if (owner == typeof(C4GenConfig) && name == nameof(C4GenConfig.Elements) && el.ValueKind == JsonValueKind.Object)
                problem = problem with
                {
                    Group = "elements",
                    Message = "elements теперь список записей реестра, а не словарь.",
                    Hint = "[ { \"type\": \"service\", \"id\": \"payments\", \"find\": [ { \"by\": \"project\", \"value\": \"Acme.Payments.Api\" } ] } ] (с v39).",
                };
            else if (expected == typeof(ElementLink) && el.ValueKind == JsonValueKind.String)
            {
                var link = new JsonObject { ["to"] = el.GetString() };
                problem = problem with
                {
                    Group = "ссылка строкой",
                    Message = "ссылка на элемент — объект { to, title }, а не строка.",
                    Hint = "{ \"to\": \"acme-portal\", \"title\": \"работает через\" } — title по желанию.",
                    Fix = new ConfigFix(ConfigFixKind.Replace, Compact(el), Compact(link)) { Value = link },
                };
            }
            problems.Add(problem);
        }

        private static ConfigProblem Unknown(Type owner, string name, string path, IEnumerable<string> known)
        {
            if (OldFieldHint(owner, name) is { } hint)
                return new ConfigProblem(path, $"поля {name} в формате c4gen больше нет.", hint) { Group = name };
            if (Similar(name, known) is { } similar)
                return new ConfigProblem(path, $"поля {name} в формате c4gen нет.", $"Возможно, {similar}.")
                {
                    Group = name,
                    Fix = new ConfigFix(ConfigFixKind.Rename, Quote(name), Quote(similar)) { Name = similar },
                };
            return new ConfigProblem(path, $"поля {name} в формате c4gen нет.", "Уберите или перенесите по c4gen.example.jsonc и справке.") { Group = name };
        }

        /// <summary>Поля прежних форматов (до v40) — куда они переехали. Перевода нет: только подсказка.</summary>
        private static string? OldFieldHint(Type owner, string name)
        {
            var key = name.ToLowerInvariant();
            if (owner == typeof(C4GenConfig))
                return key switch
                {
                    "resources" => "Ресурсы и внешние системы — записи реестра elements[] с type: resource или external (с v39).",
                    "exclude" => "Исключения проектов — exclude у источника (sources[].exclude); исключить зависимость — запись реестра с enabled: false.",
                    "advanced" or "httpconfigtemplates" or "scan" => "Настройки .NET — analyzers.dotnet.settings (вкладка «Анализаторы»).",
                    _ => null,
                };
            if (owner == typeof(SystemConfig) && key is "solutions" or "frontends" or "projects" or "elements")
                return "Что входит в систему — поле system у источника (sources[].system) или у записи реестра.";
            if (owner == typeof(AnalyzerConfig) && key == "solutions")
                return "Солюшены — источники sources[] с analyzer: dotnet.";
            if (owner == typeof(ElementEntry) && key == "match")
                return "Признаки — способы поиска find[]: project, package, code, section.";
            if (owner == typeof(ElementEntry) && key == "hosts")
                return "Адреса сервиса — способ section: { \"by\": \"section\", \"path\": \"**\", \"value\": \"*payments-api*\" }.";
            return null;
        }

        private static string Describe(Type t)
        {
            if (t == typeof(string)) return "строка";
            if (t == typeof(bool)) return "true или false";
            if (t.IsPrimitive || t == typeof(decimal)) return "число";
            if (DictionaryValue(t) is not null || t == typeof(JsonObject)) return "объект { ключ: значение }";
            if (ListItem(t) is not null) return "список [ … ]";
            return "объект { … }";
        }

        private static string Describe(JsonValueKind kind) => kind switch
        {
            JsonValueKind.Object => "объект",
            JsonValueKind.Array => "список",
            JsonValueKind.String => "строка",
            JsonValueKind.Number => "число",
            JsonValueKind.True or JsonValueKind.False => "true/false",
            JsonValueKind.Null => "null",
            _ => kind.ToString(),
        };
    }

    // ------------------------------------------------------------------ классы конфига

    private static readonly ConcurrentDictionary<Type, Dictionary<string, PropertyInfo>> MemberCache = new();

    /// <summary>Поля класса так, как их читает загрузка: имя JSON (camelCase или JsonPropertyName), без [JsonIgnore].</summary>
    private static Dictionary<string, PropertyInfo> Members(Type type) => MemberCache.GetOrAdd(type, t =>
    {
        var result = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || p.GetMethod is null) continue;
            if (p.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always }) continue;
            var name = p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            result.TryAdd(name, p);
        }
        return result;
    });

    private static Type? DictionaryValue(Type t)
    {
        var dictionary = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>)
            ? t
            : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));
        if (dictionary is null) return null;
        var args = dictionary.GetGenericArguments();
        return args[0] == typeof(string) ? args[1] : null;
    }

    private static Type? ListItem(Type t)
    {
        if (t == typeof(string)) return null;
        if (t.IsArray) return t.GetElementType();
        var list = t.IsGenericType && t.GetGenericTypeDefinition() is var d && (d == typeof(List<>) || d == typeof(IList<>) || d == typeof(IReadOnlyList<>) || d == typeof(IEnumerable<>))
            ? t
            : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IList<>));
        return list?.GetGenericArguments()[0];
    }

    /// <summary>Похожее известное имя (опечатка): расстояние 1, у длинных имён — до 2.</summary>
    private static string? Similar(string name, IEnumerable<string> known)
    {
        var limit = name.Length >= 7 ? 2 : 1;
        return known
            .Select(k => (Name: k, Distance: Distance(name.ToLowerInvariant(), k.ToLowerInvariant())))
            .Where(x => x.Distance <= limit)
            .OrderBy(x => x.Distance)
            .Select(x => x.Name)
            .FirstOrDefault();
    }

    /// <summary>Расстояние правки с перестановкой соседних букв (nmae → name — 1).</summary>
    internal static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
        {
            var cost = a[i - 1] == b[j - 1] ? 0 : 1;
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
        }
        return d[a.Length, b.Length];
    }
}

/// <summary>Где в тексте лежит значение по пути (байты UTF-8): начало и конец значения, имя поля, строка.</summary>
internal sealed record JsonSpan(int Start, int End, int NameStart, int NameEnd, int Line);

/// <summary>Пути c4gen.json → места в тексте (для строк в сообщениях и точечной замены). Пути — как у <see cref="ConfigFormat"/>.</summary>
internal static class JsonSpans
{
    private sealed class Frame(string path, bool isArray, int start, int nameStart, int nameEnd)
    {
        public string Path { get; } = path;
        public bool IsArray { get; } = isArray;
        public int Start { get; } = start;
        public int NameStart { get; } = nameStart;
        public int NameEnd { get; } = nameEnd;
        public int Index { get; set; }
    }

    public static Dictionary<string, JsonSpan> Index(byte[] utf8)
    {
        var result = new Dictionary<string, JsonSpan>(StringComparer.Ordinal);
        var lines = LineStarts(utf8);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var stack = new List<Frame>();
        string? name = null;
        int nameStart = -1, nameEnd = -1;
        try
        {
            while (reader.Read())
            {
                var start = (int)reader.TokenStartIndex;
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        name = reader.GetString();
                        nameStart = start;
                        nameEnd = start + reader.ValueSpan.Length + 2;   // с кавычками; ValueSpan — текст как в файле
                        break;
                    case JsonTokenType.StartObject or JsonTokenType.StartArray:
                        stack.Add(new Frame(Next(stack, name), reader.TokenType == JsonTokenType.StartArray, start, nameStart, nameEnd));
                        name = null;
                        nameStart = nameEnd = -1;
                        break;
                    case JsonTokenType.EndObject or JsonTokenType.EndArray:
                        var frame = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                        result[frame.Path] = new JsonSpan(frame.Start, start + 1, frame.NameStart, frame.NameEnd,
                            LineOf(lines, frame.NameStart >= 0 ? frame.NameStart : frame.Start));
                        break;
                    default:
                        var end = start + reader.ValueSpan.Length + (reader.TokenType == JsonTokenType.String ? 2 : 0);
                        result[Next(stack, name)] = new JsonSpan(start, end, nameStart, nameEnd, LineOf(lines, nameStart >= 0 ? nameStart : start));
                        name = null;
                        nameStart = nameEnd = -1;
                        break;
                }
            }
        }
        catch (JsonException)
        {
            // битый JSON: что успели разобрать
        }
        return result;
    }

    private static string Next(List<Frame> stack, string? name)
    {
        if (stack.Count == 0) return "$";
        var top = stack[^1];
        return top.IsArray ? $"{top.Path}[{top.Index++}]" : ConfigFormat.Child(top.Path, name ?? "");
    }

    private static List<int> LineStarts(byte[] utf8)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < utf8.Length; i++)
            if (utf8[i] == (byte)'\n') starts.Add(i + 1);
        return starts;
    }

    private static int LineOf(List<int> starts, int position)
    {
        var index = starts.BinarySearch(position);
        return (index >= 0 ? index : ~index - 1) + 1;
    }
}
