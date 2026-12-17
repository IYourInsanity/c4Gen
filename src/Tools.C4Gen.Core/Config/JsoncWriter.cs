using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tools.C4Gen.Config;

/// <summary>
/// Кусок файла «до / после» одной правки писателя (0.7.9): путь по ключам (как у <see cref="ConfigChange"/>), строка
/// в старом файле (с 1) и строки целиком — для «Что изменится».
/// </summary>
public sealed record JsoncEdit(string Path, int Line, string Before, string After);

/// <summary>Итог точечной записи: новый текст и правки, или почему точечно не вышло (тогда текст — прежний).</summary>
public sealed class JsoncResult
{
    public string Text { get; init; } = "";

    public IReadOnlyList<JsoncEdit> Edits { get; init; } = [];

    /// <summary>null — записано точечно; иначе — почему нет (путь, на котором разошлось).</summary>
    public string? Error { get; init; }

    public bool Ok => Error is null;

    /// <summary>
    /// Правка для изменения по ключу: та, что сделана на этом пути, над ним (запись переписана целиком) или под ним.
    /// null — правки нет (изменения не видно в тексте).
    /// </summary>
    public JsoncEdit? EditFor(string changePath)
    {
        JsoncEdit? best = null;
        foreach (var edit in Edits)
        {
            if (Contains(edit.Path, changePath))
            {
                if (best is null || !Contains(best.Path, changePath) || edit.Path.Length > best.Path.Length) best = edit;
            }
            else if (best is null && Contains(changePath, edit.Path)) best = edit;
        }
        return best;
    }

    /// <summary>Путь <paramref name="outer"/> — тот же, что <paramref name="inner"/>, или над ним.</summary>
    private static bool Contains(string outer, string inner) =>
        outer.Length == 0
        || string.Equals(outer, inner, StringComparison.OrdinalIgnoreCase)
        || inner.Length > outer.Length && inner.StartsWith(outer, StringComparison.OrdinalIgnoreCase) && inner[outer.Length] is '.' or '[';
}

/// <summary>
/// Точечная запись c4gen.json (0.7.9): к тексту файла применяется разница по ключам между тем, что в файле сейчас, и снимком
/// формы (<see cref="ConfigDiff"/>). Меняются только изменённые значения; комментарии, порядок, пустые строки и вид
/// записей остаются. Правила (макет 12):
/// <list type="bullet">
/// <item>новая запись массива — в конец, одной строкой, если соседи записаны одной строкой; новое поле — после ближайшего
/// предыдущего по порядку снимка (порядку класса);</item>
/// <item>удалённая запись или поле уходит вместе с комментариями над ним (без пустой строки между) и в конце его строки;
/// запятая у новой последней записи убирается;</item>
/// <item>значение вернули к умолчанию — ключ удаляется (снимок его не содержит; опустевший объект — тоже);</item>
/// <item>запись переименована (новый id на месте старого) — меняется только id.</item>
/// </list>
/// После правки текст читается заново, и его снимок сравнивается со снимком формы: не совпало — точечно не пишется
/// (<see cref="JsoncResult.Error"/>), решает вызывающий.
/// </summary>
public static class JsoncWriter
{
    private const int LineWidth = 120;

    private static readonly JsonDocumentOptions DocumentOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions ValueOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="text">Текст файла (с комментариями).</param>
    /// <param name="target">Снимок того, что должно быть в файле (<see cref="ConfigDiff.Snapshot"/> конфига формы).</param>
    /// <param name="baseDirectory">Папка c4gen.json — для чтения текста так же, как при загрузке.</param>
    public static JsoncResult Write(string text, JsonNode? target, string baseDirectory)
    {
        JsoncNode root;
        JsonNode? current;
        try
        {
            root = JsoncParser.Parse(text);
            current = ConfigDiff.Snapshot(C4GenConfig.Parse(text, baseDirectory));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return new JsoncResult { Text = text, Error = "текст файла не читается: " + ex.Message };
        }
        if (root is not JsoncContainer { IsArray: false } rootObject)
            return new JsoncResult { Text = text, Error = "в файле не объект JSON" };

        var context = new Context(text);
        string output;
        try
        {
            context.SyncObject(rootObject, [], current as JsonObject, target as JsonObject ?? new JsonObject(), isRoot: true);
            output = context.Apply();
        }
        catch (JsoncWriteException ex)
        {
            return new JsoncResult { Text = text, Error = ex.Message };
        }

        try
        {
            var written = ConfigDiff.Snapshot(C4GenConfig.Parse(output, baseDirectory));
            var left = ConfigDiff.Compare(written, target);
            if (left.Count > 0)
                return new JsoncResult
                {
                    Text = text,
                    Error = $"после точечной правки не совпало: {left[0].Path}" + (left.Count > 1 ? $" (и ещё {left.Count - 1})" : ""),
                };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return new JsoncResult { Text = text, Error = "после точечной правки файл не читается: " + ex.Message };
        }
        return new JsoncResult { Text = output, Edits = context.Fragments() };
    }

    private sealed class JsoncWriteException(string message) : Exception(message)
    {
    }

    private sealed record Edit(int Start, int End, string Text, string Path, int Order);

    private sealed record Insert(string Key, string? Name, JsonNode Value, JsoncMember? After, string Path);

    /// <summary>Правки одного прохода: собираются по дереву, применяются разом.</summary>
    private sealed class Context(string text)
    {
        private readonly List<Edit> edits = [];
        private readonly string newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        private readonly string unit = DetectUnit(text);

        private void Add(int start, int end, string value, string path) => edits.Add(new Edit(start, end, value, path, edits.Count));

        // ------------------------------------------------------------------ сверка

        public void SyncObject(JsoncContainer node, List<ConfigPathSegment> path, JsonObject? current, JsonObject target, bool isRoot)
        {
            var targetKeys = target.Select(p => p.Key).ToList();
            var keys = targetKeys.Concat(current?.Select(p => p.Key).Where(k => !target.ContainsKey(k)) ?? Enumerable.Empty<string>()).ToList();
            var removals = new List<(JsoncMember Member, string Path)>();
            var inserts = new List<(string Key, JsonNode Value)>();
            foreach (var key in keys)
            {
                if (isRoot && key == "$schema") continue;   // $schema не сравнивается и в существующий файл не добавляется
                JsonNode? c = null, t = null;
                current?.TryGetPropertyValue(key, out c);
                target.TryGetPropertyValue(key, out t);
                var member = Find(node, key);
                path.Add(new ConfigPathSegment(key, false));
                if (t is null)
                {
                    // ключа нет в снимке формы: вернули к умолчанию или убрали — ключ уходит из файла
                    if (c is not null && member is not null) removals.Add((member, ConfigDiff.Format(path)));
                }
                else if (member is null) inserts.Add((key, t));
                else
                {
                    c ??= Raw(member.Value);   // в снимке нет, а в файле есть (умолчание записано явно) — сверять с файлом
                    if (!JsonNode.DeepEquals(c, t)) SyncValue(member.Value, path, c, t);
                }
                path.RemoveAt(path.Count - 1);
            }

            var planned = new List<Insert>();
            foreach (var (key, value) in inserts)
            {
                JsoncMember? after = null;
                for (var i = targetKeys.IndexOf(key) - 1; i >= 0 && after is null; i--)
                    if (Find(node, targetKeys[i]) is { } m && removals.All(r => r.Member != m)) after = m;
                // в корне без предыдущих — после $schema, а не над ним
                if (after is null && isRoot && node.Members.FirstOrDefault() is { Name: "$schema" } schema && removals.All(r => r.Member != schema))
                    after = schema;
                path.Add(new ConfigPathSegment(key, false));
                planned.Add(new Insert(key, key, value, after, ConfigDiff.Format(path)));
                path.RemoveAt(path.Count - 1);
            }
            Structure(node, path, removals, planned, isRoot);
        }

        private void SyncRecords(JsoncContainer node, List<ConfigPathSegment> path, JsonArray? current, JsonArray target)
        {
            var cur = Keyed(current);
            var tgt = Keyed(target);
            var txt = node.Members.Select((m, i) => (Key: KeyOfText(m.Value) ?? "#" + i, Member: m)).ToList();
            // повтор ключа — всё по номерам (как в ConfigDiff)
            if (Duplicates(cur.Select(x => x.Key)) || Duplicates(tgt.Select(x => x.Key)) || Duplicates(txt.Select(x => x.Key)))
            {
                cur = cur.Select((x, i) => ("#" + i, x.Item)).ToList();
                tgt = tgt.Select((x, i) => ("#" + i, x.Item)).ToList();
                txt = txt.Select((x, i) => ("#" + i, x.Member)).ToList();
            }

            JsoncMember TextItem(string key) =>
                txt.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase)).Member
                ?? throw new JsoncWriteException($"{ConfigDiff.Format(path)}[{key}] не найдена в тексте файла");

            var curKeys = cur.Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tgtKeys = tgt.Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // переименование: удалённая и добавленная запись на одном месте — правка на месте (меняется только id)
            var removedAt = cur.Select((x, i) => (x.Key, x.Item, Index: i)).Where(x => !tgtKeys.Contains(x.Key)).ToDictionary(x => x.Index);
            var renamed = new Dictionary<string, (string Key, JsonObject Item)>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < tgt.Count; i++)
                if (!curKeys.Contains(tgt[i].Key) && removedAt.Remove(i, out var old))
                    renamed[tgt[i].Key] = (old.Key, old.Item);

            var removals = new List<(JsoncMember Member, string Path)>();
            var appends = new List<(string Key, JsonObject Item)>();
            foreach (var (key, item) in tgt)
            {
                path.Add(new ConfigPathSegment(key, true));
                if (curKeys.Contains(key))
                {
                    var before = cur.First(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase)).Item;
                    if (!JsonNode.DeepEquals(before, item)) SyncValue(TextItem(key).Value, path, before, item);
                }
                else if (renamed.TryGetValue(key, out var old)) SyncValue(TextItem(old.Key).Value, path, old.Item, item);
                else appends.Add((key, item));
                path.RemoveAt(path.Count - 1);
            }
            foreach (var (_, old) in removedAt.OrderBy(x => x.Key))
            {
                path.Add(new ConfigPathSegment(old.Key, true));
                removals.Add((TextItem(old.Key), ConfigDiff.Format(path)));
                path.RemoveAt(path.Count - 1);
            }

            var survivors = node.Members.Where(m => removals.All(r => r.Member != m)).ToList();
            var last = survivors.LastOrDefault();
            var inserts = new List<Insert>();
            foreach (var (key, item) in appends)
            {
                path.Add(new ConfigPathSegment(key, true));
                inserts.Add(new Insert(key, null, item, last, ConfigDiff.Format(path)));
                path.RemoveAt(path.Count - 1);
            }
            Structure(node, path, removals, inserts, isRoot: false);
        }

        private void SyncValue(JsoncNode node, List<ConfigPathSegment> path, JsonNode? current, JsonNode target)
        {
            if (target is JsonObject obj && node is JsoncContainer { IsArray: false } container && current is JsonObject or null)
            {
                SyncObject(container, path, current as JsonObject, obj, isRoot: false);
                return;
            }
            if (target is JsonArray array && node is JsoncContainer { IsArray: true } list && IsRecords(current, array))
            {
                SyncRecords(list, path, current as JsonArray, array);
                return;
            }
            Add(node.Start, node.End, Render(target, IndentOf(node.Start), single: SameLine(node.Start, node.End)), ConfigDiff.Format(path));
        }

        // ------------------------------------------------------------------ состав контейнера

        private void Structure(JsoncContainer node, List<ConfigPathSegment> path, List<(JsoncMember Member, string Path)> removals,
            List<Insert> inserts, bool isRoot)
        {
            if (removals.Count == 0 && inserts.Count == 0) return;
            var survivors = node.Members.Where(m => removals.All(r => r.Member != m)).ToList();
            var single = SameLine(node.Start, node.End);
            if (single || !Tidy(node) || survivors.Count == 0)
            {
                // пустой массив, в который добавляют записи, — многострочно, как реестр
                var multiline = !single || node.Members.Count == 0 && node.IsArray && inserts.Any(x => x.Value is JsonObject);
                Rebuild(node, path, survivors, inserts, multiline, isRoot);
                return;
            }

            foreach (var (member, memberPath) in removals)
                Add(LeadingStart(member), LineEndAfter(member), "", memberPath);

            var last = survivors[^1];
            var appendsAtEnd = inserts.Any(i => i.After == last);
            // убрали записи после последней оставшейся — её запятая повисла бы
            if (last != node.Members[^1] && last.Comma >= 0 && !appendsAtEnd)
                Add(last.Comma, last.Comma + 1, "", removals[0].Path);

            foreach (var group in inserts.GroupBy(i => i.After))
            {
                var after = group.Key;
                var items = group.ToList();
                if (after is null)
                {
                    // перед первой оставшейся (поле без предыдущих по порядку)
                    var first = survivors[0];
                    var indent = IndentOf(first.Start);
                    var at = LeadingStart(first);
                    foreach (var insert in items)
                        Add(at, at, indent + Member(insert, indent, node, isRoot) + "," + newLine, insert.Path);
                    continue;
                }
                var isLast = after == last;
                if (isLast && after.Comma < 0) Add(after.End, after.End, ",", items[0].Path);
                var lineIndent = IndentOf(after.Start);
                var position = LineEndAfter(after);
                for (var k = 0; k < items.Count; k++)
                {
                    var comma = isLast && k == items.Count - 1 ? "" : ",";
                    Add(position, position, lineIndent + Member(items[k], lineIndent, node, isRoot) + comma + newLine, items[k].Path);
                }
            }
        }

        /// <summary>
        /// Контейнер в одну строку или неровный (два поля на строке, скобка на строке поля) — переписать целиком: оставшиеся
        /// поля — как в файле (с правками внутри), новые — в конец или после предыдущего. Комментарии внутри такого
        /// контейнера между полями не сохраняются.
        /// </summary>
        private void Rebuild(JsoncContainer node, List<ConfigPathSegment> path, List<JsoncMember> survivors, List<Insert> inserts,
            bool multiline, bool isRoot)
        {
            var nested = edits.Where(e => e.Start >= node.Start && e.End <= node.End).ToList();
            edits.RemoveAll(e => nested.Contains(e));
            var indent = IndentOf(node.Start);
            var inner = indent + unit;
            var parts = new List<string>();
            void AddInserts(JsoncMember? after)
            {
                foreach (var insert in inserts.Where(i => i.After == after))
                    parts.Add(Member(insert, multiline ? inner : "", node, isRoot, inline: !multiline));
            }
            AddInserts(null);
            foreach (var member in survivors)
            {
                parts.Add(Splice(member.Start, member.End, nested));
                AddInserts(member);
            }
            var open = node.IsArray ? "[" : "{";
            var close = node.IsArray ? "]" : "}";
            var value = parts.Count == 0 ? open + close
                : multiline ? open + newLine + string.Join("," + newLine, parts.Select(p => inner + p)) + newLine + indent + close
                : open + " " + string.Join(", ", parts) + " " + close;
            Add(node.Start, node.End, value, ConfigDiff.Format(path));
        }

        /// <summary>Текст нового поля или записи: «"имя": значение» или запись — одной строкой, если соседи так записаны.</summary>
        private string Member(Insert insert, string indent, JsoncContainer container, bool isRoot, bool inline = false)
        {
            if (insert.Name is null)
            {
                // запись массива: как соседи; соседей нет — одной строкой, если помещается
                var neighbor = container.Members.LastOrDefault();
                var oneLine = inline || (neighbor is not null
                    ? SameLine(neighbor.Value.Start, neighbor.Value.End)
                    : indent.Length + ConfigFormat.Compact(insert.Value).Length <= LineWidth);
                return oneLine ? ConfigFormat.Compact(insert.Value) : Pretty(insert.Value, indent);
            }
            var prefix = Quote(insert.Name) + ": ";
            if (inline || insert.Value is not (JsonObject or JsonArray)) return prefix + ConfigFormat.Compact(insert.Value);
            var compact = ConfigFormat.Compact(insert.Value);
            var structured = insert.Value is JsonObject || insert.Value is JsonArray a && a.Any(x => x is JsonObject);
            return prefix + (structured && (isRoot || indent.Length + prefix.Length + compact.Length > LineWidth) ? Pretty(insert.Value, indent) : compact);
        }

        /// <summary>Значение на место старого: в одну строку или многострочно с отступом строки.</summary>
        private string Render(JsonNode value, string indent, bool single) =>
            single || value is not (JsonObject or JsonArray) ? ConfigFormat.Compact(value) : Pretty(value, indent);

        /// <summary>Многострочно: объекты по полю на строку, массивы значений — одной строкой, записи — одной, если помещаются.</summary>
        private string Pretty(JsonNode? value, string indent)
        {
            var inner = indent + unit;
            switch (value)
            {
                case JsonObject { Count: 0 }:
                    return "{}";
                case JsonObject obj:
                    return "{" + newLine + string.Join("," + newLine, obj.Select(p => inner + Quote(p.Key) + ": " + Pretty(p.Value, inner)))
                           + newLine + indent + "}";
                case JsonArray { Count: 0 }:
                    return "[]";
                case JsonArray array when array.All(x => x is not JsonObject):
                    return ConfigFormat.Compact(array);
                case JsonArray array:
                    return "[" + newLine + string.Join("," + newLine, array.Select(x =>
                    {
                        var compact = ConfigFormat.Compact(x);
                        return inner + (inner.Length + compact.Length <= LineWidth ? compact : Pretty(x, inner));
                    })) + newLine + indent + "]";
                default:
                    return ConfigFormat.Compact(value);
            }
        }

        // ------------------------------------------------------------------ применение и куски «до / после»

        private List<Edit> Ordered() => edits.OrderBy(e => e.Start).ThenBy(e => e.End).ThenBy(e => e.Order).ToList();

        public string Apply()
        {
            var output = new StringBuilder(text.Length + 256);
            var position = 0;
            foreach (var edit in Ordered())
            {
                if (edit.Start < position)
                    throw new JsoncWriteException($"правки пересекаются ({edit.Path}, строка {LineOf(edit.Start)})");
                output.Append(text, position, edit.Start - position).Append(edit.Text);
                position = edit.End;
            }
            output.Append(text, position, text.Length - position);
            return output.ToString();
        }

        /// <summary>Правки по путям: строки старого файла целиком и те же строки после правок этого пути.</summary>
        public IReadOnlyList<JsoncEdit> Fragments()
        {
            var result = new List<JsoncEdit>();
            foreach (var group in Ordered().GroupBy(e => e.Path))
            {
                var items = group.ToList();
                var start = LineStart(items.Min(e => e.Start));
                var end = items.Max(e => e.End);
                // до конца строки, на которой кончается правка; правка, кончающаяся переводом строки, уже дошла до конца
                if (!(end > start && text[end - 1] == '\n'))
                {
                    var newline = text.IndexOf('\n', end);
                    end = newline < 0 ? text.Length : newline + 1;
                }
                var before = text[start..end];
                var after = new StringBuilder();
                var position = start;
                foreach (var edit in items)
                {
                    if (edit.Start < position) continue;
                    after.Append(text, position, edit.Start - position).Append(edit.Text);
                    position = edit.End;
                }
                after.Append(text, position, end - position);
                result.Add(new JsoncEdit(group.Key, LineOf(start), Trim(before), Trim(after.ToString())));
            }
            return result;
        }

        private static string Trim(string lines) => lines.TrimEnd('\r', '\n');

        private string Splice(int start, int end, List<Edit> nested)
        {
            var result = new StringBuilder();
            var position = start;
            foreach (var edit in nested.Where(e => e.Start >= start && e.End <= end).OrderBy(e => e.Start).ThenBy(e => e.End).ThenBy(e => e.Order))
            {
                if (edit.Start < position) continue;
                result.Append(text, position, edit.Start - position).Append(edit.Text);
                position = edit.End;
            }
            result.Append(text, position, end - position);
            return result.ToString();
        }

        // ------------------------------------------------------------------ строки текста

        /// <summary>Каждое поле на своих строках (до него — только отступ, после — запятая и комментарий), скобка — на своей строке.</summary>
        private bool Tidy(JsoncContainer node)
        {
            if (node.Members.Any(m => !Alone(m))) return false;
            var closeLine = LineStart(node.End - 1);
            return text.AsSpan(closeLine, node.End - 1 - closeLine).IsWhiteSpace();
        }

        private bool Alone(JsoncMember member)
        {
            var lineStart = LineStart(member.Start);
            if (!text.AsSpan(lineStart, member.Start - lineStart).IsWhiteSpace()) return false;
            var end = LineEndAfter(member);
            return end >= 0 && (member.Comma < 0 || member.Comma < end);
        }

        /// <summary>Начало строки первого комментария над полем (подряд, без пустой строки), иначе начало строки поля.</summary>
        private int LeadingStart(JsoncMember member)
        {
            var current = LineStart(member.Start);
            while (current > 0)
            {
                var previous = LineStart(current - 1);
                var line = text[previous..(current - 1)].Trim();
                if (line.StartsWith("//", StringComparison.Ordinal)
                    || line.StartsWith("/*", StringComparison.Ordinal) && line.EndsWith("*/", StringComparison.Ordinal))
                {
                    current = previous;
                    continue;
                }
                break;
            }
            return current;
        }

        /// <summary>Конец строки поля — после запятой и комментария в конце строки, с переводом строки; -1 — на строке есть ещё что-то.</summary>
        private int LineEndAfter(JsoncMember member)
        {
            var i = SkipSpaces(member.End);
            if (i < text.Length && text[i] == ',') i = SkipSpaces(i + 1);
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0) return -1;
                var lineEnd = text.IndexOf('\n', i);
                if (lineEnd >= 0 && lineEnd < close) return -1;   // многострочный комментарий
                i = SkipSpaces(close + 2);
            }
            if (i < text.Length && text[i] == '\r') i++;
            if (i < text.Length && text[i] == '\n') return i + 1;
            return i >= text.Length ? text.Length : -1;
        }

        private int SkipSpaces(int i)
        {
            while (i < text.Length && text[i] is ' ' or '\t') i++;
            return i;
        }

        private int LineStart(int position)
        {
            if (position <= 0) return 0;
            var newline = text.LastIndexOf('\n', Math.Min(position, text.Length) - 1);
            return newline + 1;
        }

        private string IndentOf(int position)
        {
            var start = LineStart(position);
            var end = start;
            while (end < text.Length && text[end] is ' ' or '\t') end++;
            return text[start..end];
        }

        private bool SameLine(int start, int end) => text.IndexOf('\n', start, Math.Max(0, end - start)) < 0;

        private int LineOf(int position)
        {
            var line = 1;
            for (var i = 0; i < position && i < text.Length; i++)
                if (text[i] == '\n') line++;
            return line;
        }

        // ------------------------------------------------------------------ значения из текста

        private JsonNode? Raw(JsoncNode node)
        {
            try
            {
                return JsonNode.Parse(text[node.Start..node.End], null, DocumentOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private string? KeyOfText(JsoncNode node) => node is JsoncContainer { IsArray: false } && Raw(node) is JsonObject obj ? ConfigDiff.KeyOf(obj) : null;

        private static JsoncMember? Find(JsoncContainer node, string name) =>
            node.Members.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

        private static List<(string Key, JsonObject Item)> Keyed(JsonArray? array) =>
            Items(array).Select((x, i) => (Key: x is JsonObject o ? ConfigDiff.KeyOf(o) ?? "#" + i : "#" + i, Item: x as JsonObject ?? new JsonObject()))
            .ToList();

        private static IEnumerable<JsonNode?> Items(JsonNode? array) => array as JsonArray ?? Enumerable.Empty<JsonNode?>();

        private static bool Duplicates(IEnumerable<string> keys) => keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);

        private static bool IsRecords(JsonNode? current, JsonArray target)
        {
            var all = Items(current).Concat(target).ToList();
            return all.Count > 0 && all.All(x => x is JsonObject);
        }

        /// <summary>Шаг отступа файла: наименьший отступ строк с полями; нет — два пробела.</summary>
        private static string DetectUnit(string text)
        {
            string? best = null;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var i = 0;
                while (i < line.Length && line[i] is ' ' or '\t') i++;
                if (i == 0 || i == line.Length || line[i] is not ('"' or '{' or '[')) continue;
                if (best is null || i < best.Length) best = line[..i];
            }
            return best ?? "  ";
        }
    }

    private static string Quote(string name) => JsonSerializer.Serialize(name, ValueOptions);
}

// ====================================================================== дерево текста

internal abstract class JsoncNode
{
    public int Start { get; set; }
    public int End { get; set; }
}

internal sealed class JsoncScalar : JsoncNode
{
}

internal sealed class JsoncContainer : JsoncNode
{
    public bool IsArray { get; init; }
    public List<JsoncMember> Members { get; } = [];
}

/// <summary>Поле объекта или запись массива: имя (у поля), значение, запятая после.</summary>
internal sealed class JsoncMember
{
    public string? Name { get; set; }
    public int NameStart { get; set; } = -1;
    public JsoncNode Value { get; set; } = null!;
    public int Comma { get; set; } = -1;
    public int Start => NameStart >= 0 ? NameStart : Value.Start;
    public int End => Value.End;
}

/// <summary>Разбор JSONC (комментарии // и /* */, висячие запятые) в дерево с местами в тексте (индексы символов).</summary>
internal sealed class JsoncParser
{
    private readonly string s;
    private int i;

    private JsoncParser(string text) => s = text;

    public static JsoncNode Parse(string text)
    {
        var parser = new JsoncParser(text);
        parser.Skip();
        var value = parser.Value();
        parser.Skip();
        if (parser.i < text.Length) throw parser.Error("лишний текст после конца");
        return value;
    }

    private void Skip()
    {
        while (i < s.Length)
        {
            var c = s[i];
            if (c is ' ' or '\t' or '\r' or '\n' or '\uFEFF')
            {
                i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                var close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0) throw Error("комментарий /* не закрыт");
                i = close + 2;
                continue;
            }
            break;
        }
    }

    private JsoncNode Value()
    {
        if (i >= s.Length) throw Error("неожиданный конец текста");
        var c = s[i];
        if (c is '{' or '[') return Container();
        var start = i;
        if (c == '"')
        {
            ReadString();
            return new JsoncScalar { Start = start, End = i };
        }
        while (i < s.Length && s[i] is not (',' or '}' or ']' or ':' or ' ' or '\t' or '\r' or '\n' or '/')) i++;
        if (i == start) throw Error($"неожиданный знак «{c}»");
        return new JsoncScalar { Start = start, End = i };
    }

    private void ReadString()
    {
        i++;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\') i += 2;
            else if (c == '"')
            {
                i++;
                return;
            }
            else if (c == '\n') throw Error("строка не закрыта");
            else i++;
        }
        throw Error("строка не закрыта");
    }

    private JsoncContainer Container()
    {
        var node = new JsoncContainer { Start = i, IsArray = s[i] == '[' };
        var close = node.IsArray ? ']' : '}';
        i++;
        while (true)
        {
            Skip();
            if (i >= s.Length) throw Error($"не закрыта «{(node.IsArray ? '[' : '{')}»");
            if (s[i] == close)
            {
                i++;
                node.End = i;
                return node;
            }
            var member = new JsoncMember();
            if (!node.IsArray)
            {
                if (s[i] != '"') throw Error("ожидалось имя поля в кавычках");
                member.NameStart = i;
                ReadString();
                member.Name = JsonSerializer.Deserialize<string>(s[member.NameStart..i]) ?? "";
                Skip();
                if (i >= s.Length || s[i] != ':') throw Error("ожидалось «:»");
                i++;
                Skip();
            }
            member.Value = Value();
            node.Members.Add(member);
            Skip();
            if (i < s.Length && s[i] == ',')
            {
                member.Comma = i;
                i++;
                continue;
            }
            if (i < s.Length && s[i] == close) continue;
            throw Error("ожидалась «,»");
        }
    }

    private JsonException Error(string message)
    {
        var line = 1;
        for (var k = 0; k < i && k < s.Length; k++)
            if (s[k] == '\n') line++;
        return new JsonException($"{message} (строка {line})");
    }
}
