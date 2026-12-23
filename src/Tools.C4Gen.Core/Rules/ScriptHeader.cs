namespace Tools.C4Gen.Rules;

/// <summary>Что делает скрипт: связи модели, проверка, шаблон кода или общие функции.</summary>
public enum ScriptType { Model, Check, Template, Library }

/// <summary>Когда скрипт запускается сам: при генерации модели и при проверке качества.</summary>
[Flags]
public enum ScriptRun { None = 0, Generate = 1, Analyze = 2 }

/// <summary>К каким файлам применять скрипт (маски как в <see cref="RuleGlob"/>).</summary>
public sealed record ScriptApplies(IReadOnlyList<string> Files, IReadOnlyList<string> Except);

/// <summary>Метаданные скрипта из блока <c>script { … }</c> в начале файла.</summary>
public sealed record ScriptHeader(string Title, ScriptType Type, bool Enabled, ScriptRun Run, ScriptApplies? Applies, IReadOnlyList<string> Tags);

/// <summary>Ошибка в метаданных: строка файла (с 1) и текст.</summary>
public sealed record ScriptProblem(int Line, string Message);

/// <param name="Header">Заполнен всегда: без блока это model, generate, включён; заголовок — первый комментарий.</param>
/// <param name="Found">Блок script есть в начале файла.</param>
public sealed record ScriptHeaderResult(ScriptHeader Header, IReadOnlyList<ScriptProblem> Problems, bool Found)
{
    /// <summary>Блок не разобран: править его по полям нельзя.</summary>
    public bool Broken { get; init; }

    /// <summary>type указан и такого типа нет. В Header при этом model.</summary>
    public bool UnknownType { get; init; }
}

/// <summary>
/// Читает блок <c>script { … }</c> по тексту, без выполнения скрипта: список, фильтры и выбор файлов для запуска не должны
/// зависеть от кода. Поэтому в блоке допустимы только значения: строки, true и false, списки строк.
/// </summary>
public static class ScriptHeaderReader
{
    private static readonly string[] Fields = ["title", "type", "enabled", "run", "applies", "tags"];

    private static readonly IReadOnlyDictionary<string, ScriptType> Types = new Dictionary<string, ScriptType>(StringComparer.Ordinal)
    {
        ["model"] = ScriptType.Model, ["check"] = ScriptType.Check, ["template"] = ScriptType.Template, ["library"] = ScriptType.Library,
    };

    private static readonly IReadOnlyDictionary<string, ScriptRun> Runs = new Dictionary<string, ScriptRun>(StringComparer.Ordinal)
    {
        ["generate"] = ScriptRun.Generate, ["analyze"] = ScriptRun.Analyze,
    };

    /// <summary>Имя типа, как оно пишется в скрипте.</summary>
    public static string NameOf(ScriptType type) => Types.First(t => t.Value == type).Key;

    /// <summary>Какие запуски допустимы для типа.</summary>
    public static ScriptRun Allowed(ScriptType type) => type switch
    {
        ScriptType.Model => ScriptRun.Generate,
        ScriptType.Check => ScriptRun.Generate | ScriptRun.Analyze,
        ScriptType.Template => ScriptRun.Analyze,
        _ => ScriptRun.None,
    };

    internal static ScriptRun DefaultRun(ScriptType type) => type == ScriptType.Check ? ScriptRun.Analyze : Allowed(type);

    public static ScriptHeaderResult Read(string name, string code)
    {
        var title = FirstComment(code);
        ScriptBlock? block;
        try
        {
            block = ScriptBlock.Parse(code);
        }
        catch (ScriptBlockException ex)
        {
            return new ScriptHeaderResult(Default(title), new[] { new ScriptProblem(ex.Line, ex.Message) }, Found: true) { Broken = true };
        }
        if (block is null) return new ScriptHeaderResult(Default(title), Array.Empty<ScriptProblem>(), Found: false);

        var problems = new List<ScriptProblem>();
        var fields = new Dictionary<string, ScriptValue>(StringComparer.Ordinal);
        foreach (var (key, value) in block.Table.Entries)
        {
            if (key is null) problems.Add(new ScriptProblem(value.Line, "script: у значения нет имени поля."));
            else if (!Fields.Contains(key)) problems.Add(new ScriptProblem(value.Line, $"script.{key}: такого поля нет. Есть: {string.Join(", ", Fields)}."));
            else if (!fields.TryAdd(key, value)) problems.Add(new ScriptProblem(value.Line, $"script.{key}: поле указано дважды."));
        }

        if (fields.TryGetValue("title", out var titleValue))
        {
            if (titleValue.Text is { } text && text.Trim().Length > 0) title = text.Trim();
            else problems.Add(new ScriptProblem(titleValue.Line, "script.title: нужна непустая строка."));
        }

        var type = ScriptType.Model;
        var typeKnown = true;
        if (fields.TryGetValue("type", out var typeValue) && (typeValue.Text is null || !Types.TryGetValue(typeValue.Text, out type)))
        {
            typeKnown = false;
            problems.Add(new ScriptProblem(typeValue.Line, $"script.type: нужно одно из {string.Join(", ", Types.Keys)}."));
        }

        var enabled = true;
        if (fields.TryGetValue("enabled", out var enabledValue))
        {
            if (enabledValue.Flag is { } flag) enabled = flag;
            else problems.Add(new ScriptProblem(enabledValue.Line, "script.enabled: нужно true или false."));
        }

        var run = DefaultRun(type);
        if (fields.TryGetValue("run", out var runValue) && Strings(runValue, "run", problems) is { } names)
        {
            var parsed = ScriptRun.None;
            var valid = true;
            foreach (var item in names)
            {
                if (Runs.TryGetValue(item, out var one)) parsed |= one;
                else
                {
                    valid = false;
                    problems.Add(new ScriptProblem(runValue.Line, $"script.run: «{item}» нет. Есть: {string.Join(", ", Runs.Keys)}."));
                }
            }
            if (valid && typeKnown)
            {
                var allowed = Allowed(type);
                if ((parsed & ~allowed) != 0)
                    problems.Add(new ScriptProblem(runValue.Line, type == ScriptType.Library
                        ? "script.run: library сама не запускается, уберите run."
                        : $"script.run: для {NameOf(type)} допустимо {string.Join(", ", Runs.Where(r => allowed.HasFlag(r.Value)).Select(r => r.Key))}."));
                else if (parsed == ScriptRun.None && type != ScriptType.Library)
                    problems.Add(new ScriptProblem(runValue.Line, "script.run: пустой список. Чтобы выключить скрипт, поставьте enabled = false."));
                else run = parsed;
            }
        }

        ScriptApplies? applies = null;
        if (fields.TryGetValue("applies", out var appliesValue))
        {
            if (typeKnown && type is ScriptType.Model or ScriptType.Library)
                problems.Add(new ScriptProblem(appliesValue.Line, $"script.applies: только для check и template, а тип скрипта — {NameOf(type)}."));
            else applies = ReadApplies(appliesValue, problems);
        }

        IReadOnlyList<string> tags = Array.Empty<string>();
        if (fields.TryGetValue("tags", out var tagsValue) && Strings(tagsValue, "tags", problems) is { } tagNames)
            tags = tagNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return new ScriptHeaderResult(new ScriptHeader(title, type, enabled, run, applies, tags),
            problems.OrderBy(p => p.Line).ToList(), Found: true) { UnknownType = !typeKnown };
    }

    private static ScriptHeader Default(string title) =>
        new(title, ScriptType.Model, true, ScriptRun.Generate, null, Array.Empty<string>());

    private static ScriptApplies? ReadApplies(ScriptValue value, List<ScriptProblem> problems)
    {
        if (value.Entries is null)
        {
            problems.Add(new ScriptProblem(value.Line, "script.applies: нужна таблица { files = маски, except = маски }."));
            return null;
        }
        IReadOnlyList<string>? files = null, except = null;
        foreach (var (key, item) in value.Entries)
        {
            switch (key)
            {
                case "files":
                    files = Strings(item, "applies.files", problems);
                    break;
                case "except":
                    except = Strings(item, "applies.except", problems);
                    break;
                default:
                    problems.Add(new ScriptProblem(item.Line, key is null
                        ? "script.applies: у значения нет имени поля."
                        : $"script.applies.{key}: такого поля нет. Есть: files, except."));
                    break;
            }
        }
        if (files is { Count: > 0 }) return new ScriptApplies(files, except ?? Array.Empty<string>());
        if (!problems.Any(p => p.Message.StartsWith("script.applies", StringComparison.Ordinal)))
            problems.Add(new ScriptProblem(value.Line, "script.applies.files: укажите хотя бы одну маску."));
        return null;
    }

    /// <summary>Строка или список строк.</summary>
    private static List<string>? Strings(ScriptValue value, string field, List<ScriptProblem> problems)
    {
        if (value.Text is { } one && one.Trim().Length > 0) return [one.Trim()];
        if (value.Entries is { } items && items.All(i => i.Key is null && i.Value.Text is { } text && text.Trim().Length > 0))
            return items.Select(i => i.Value.Text!.Trim()).ToList();
        problems.Add(new ScriptProblem(value.Line, $"script.{field}: нужна строка или список строк."));
        return null;
    }

    private static string FirstComment(string code)
    {
        var first = code.TrimStart('\uFEFF').Split('\n', 2)[0].Trim();
        return first.StartsWith("--", StringComparison.Ordinal) && !first.StartsWith("--[", StringComparison.Ordinal) ? first[2..].Trim() : "";
    }
}

/// <summary>
/// Точечная правка метаданных в тексте скрипта: остальной текст, комментарии и отступы не меняются.
/// Поля нет — оно добавляется в блок, блока нет — короткий блок после первого комментария.
/// Методы возвращают null, если блок не разобран: править его вслепую нельзя.
/// </summary>
public static class ScriptHeaderWriter
{
    /// <summary>Порядок полей в блоке: новое поле встаёт после предыдущего по этому списку.</summary>
    private static readonly string[] Order = ["title", "type", "enabled", "run", "applies", "tags"];

    public static string? SetEnabled(string code, bool enabled) =>
        enabled && ScriptHeaderReader.Read("", code) is { Found: false } ? code : Set(code, "enabled", enabled ? "true" : "false");

    /// <summary>Пустое название убирает поле: вместо него снова первый комментарий.</summary>
    public static string? SetTitle(string code, string title) => Set(code, "title", title.Trim() is { Length: > 0 } text ? Quote(text) : null);

    public static string? SetTags(string code, IReadOnlyList<string> tags) => Set(code, "tags", tags.Count == 0 ? null : List(tags));

    /// <summary>Сменить тип. Запуск возвращается к обычному для типа, applies убирается там, где его не бывает.</summary>
    public static string? SetType(string code, ScriptType type)
    {
        var read = ScriptHeaderReader.Read("", code);
        if (read.Broken) return null;
        if (!read.UnknownType && read.Header.Type == type) return code;
        var changed = Set(code, "type", Quote(ScriptHeaderReader.NameOf(type)));
        if (changed is not null) changed = Set(changed, "run", null);
        return changed is not null && type is ScriptType.Model or ScriptType.Library ? Set(changed, "applies", null) : changed;
    }

    /// <summary>
    /// Включить или убрать один запуск. Убран последний — скрипт выключается; у выключенного нажатый запуск становится единственным.
    /// </summary>
    public static string? ToggleRun(string code, ScriptRun run)
    {
        var read = ScriptHeaderReader.Read("", code);
        if (read.Broken) return null;
        var next = read.Header.Enabled ? read.Header.Run ^ run : run;
        if (next == ScriptRun.None) return SetEnabled(code, false);
        var changed = read.Header.Enabled ? code : SetEnabled(code, true);
        if (changed is null || next == read.Header.Run) return changed;
        var names = new[] { (ScriptRun.Generate, "generate"), (ScriptRun.Analyze, "analyze") };
        return Set(changed, "run", List(names.Where(n => next.HasFlag(n.Item1)).Select(n => n.Item2).ToList()));
    }

    /// <summary>Маски applies.files. Пустой список — все файлы; исключения except сохраняются.</summary>
    public static string? SetFiles(string code, IReadOnlyList<string> files)
    {
        var read = ScriptHeaderReader.Read("", code);
        if (read.Broken) return null;
        var except = read.Header.Applies?.Except ?? Array.Empty<string>();
        if (files.Count == 0 && except.Count == 0) return Set(code, "applies", null);
        var masks = files.Count == 0 ? "\"**/*\"" : files.Count == 1 ? Quote(files[0]) : List(files);
        // applies уже есть — меняется только files, комментарии внутри таблицы остаются
        if (Parse(code)?.Table.Entries.FirstOrDefault(e => e.Key == "applies").Value is { Entries: { } fields } applies)
            return fields.FirstOrDefault(e => e.Key == "files").Value is { } value
                ? code[..value.Start] + masks + code[value.End..]
                : code.Insert(applies.Start + 1, $" files = {masks},");
        return Set(code, "applies", $"{{ files = {masks}{(except.Count == 0 ? "" : ", except = " + List(except))} }}");
    }

    /// <summary>Метки из поля ввода: через запятую, без повторов.</summary>
    public static IReadOnlyList<string> Split(string text) =>
        text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Маски из поля ввода. «~» в начале — одно регулярное выражение: в нём запятая не разделитель.</summary>
    public static IReadOnlyList<string> SplitMasks(string text) => text.TrimStart().StartsWith('~') ? new[] { text.Trim() } : Split(text);

    private static ScriptBlock? Parse(string code)
    {
        try
        {
            return ScriptBlock.Parse(code);
        }
        catch (ScriptBlockException)
        {
            return null;
        }
    }

    /// <summary>literal = null — убрать поле.</summary>
    private static string? Set(string code, string field, string? literal)
    {
        if (ScriptHeaderReader.Read("", code).Broken) return null;
        var newLine = code.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (Parse(code) is not { } block) return literal is null ? code : AddBlock(code, $"script {{ {field} = {literal} }}{newLine}", newLine);

        var entries = block.Table.Entries;
        if (entries.FirstOrDefault(e => e.Key == field).Value is { } found)
            return literal is null ? Remove(code, found) : code[..found.Start] + literal + code[found.End..];
        if (literal is null) return code;
        // enabled — первым: выключенный скрипт видно сразу
        var place = field == "enabled" ? 0 : Array.IndexOf(Order, field);
        var previous = entries.LastOrDefault(e => e.Key is { } key && Array.IndexOf(Order, key) is >= 0 and var index && index < place).Value;
        return previous is null ? AddFirst(code, block.Table.Start + 1, $"{field} = {literal}", newLine)
            : AddAfter(code, previous, $"{field} = {literal}", newLine);
    }

    private static string AddBlock(string code, string line, string newLine)
    {
        var at = code.StartsWith('\uFEFF') ? 1 : 0;
        var end = code.IndexOf('\n', at);
        var firstLine = (end < 0 ? code[at..] : code[at..end]).TrimStart();
        if (!firstLine.StartsWith("--", StringComparison.Ordinal) || firstLine.StartsWith("--[", StringComparison.Ordinal))
            return code.Insert(at, line);
        return end < 0 ? code + newLine + line : code.Insert(end + 1, line);
    }

    private static string AddFirst(string code, int open, string text, string newLine)
    {
        var rest = open;
        while (rest < code.Length && code[rest] is ' ' or '\t' or '\r') rest++;
        if (rest >= code.Length || code[rest] != '\n') return code.Insert(open, $" {text},");
        var indentEnd = rest + 1;
        while (indentEnd < code.Length && code[indentEnd] is ' ' or '\t') indentEnd++;
        var indent = indentEnd < code.Length && code[indentEnd] is not ('}' or '\r' or '\n') ? code[(rest + 1)..indentEnd] : "  ";
        return code.Insert(rest + 1, $"{indent}{text},{newLine}");
    }

    private static string AddAfter(string code, ScriptValue previous, string text, string newLine)
    {
        var separator = ScriptBlock.AfterSeparator(code, previous.End);
        var comma = separator is null ? "" : ",";
        if (separator is null) code = code.Insert(previous.End, ",");
        var at = separator ?? previous.End + 1;
        var lineStart = code.LastIndexOf('\n', previous.From) + 1;
        var indent = code[lineStart..previous.From];
        var lineEnd = code.IndexOf('\n', at);
        // поле на своей строке — новое на следующей, комментарий в конце строки остаётся у своего поля
        if (string.IsNullOrWhiteSpace(indent) && lineEnd >= 0 && code[at..lineEnd].Trim() is var tail
            && (tail.Length == 0 || tail.StartsWith("--", StringComparison.Ordinal) && !tail.StartsWith("--[", StringComparison.Ordinal)))
            return code.Insert(lineEnd + 1, $"{indent}{text},{newLine}");
        return code.Insert(at, $" {text}{comma}");
    }

    private static string Remove(string code, ScriptValue value)
    {
        var end = ScriptBlock.AfterSeparator(code, value.End) ?? value.End;
        var lineStart = code.LastIndexOf('\n', value.From) + 1;
        var lineEnd = code.IndexOf('\n', end);
        if (lineEnd >= 0 && string.IsNullOrWhiteSpace(code[lineStart..value.From]) && string.IsNullOrWhiteSpace(code[end..lineEnd]))
            return code.Remove(lineStart, lineEnd + 1 - lineStart);
        while (end < code.Length && code[end] is ' ' or '\t') end++;
        return code.Remove(value.From, end - value.From);
    }

    private static string List(IReadOnlyList<string> items) => "{ " + string.Join(", ", items.Select(Quote)) + " }";

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal) + "\"";
}

internal sealed class ScriptBlockException(int line, string message) : Exception(message)
{
    public int Line { get; } = line;
}

/// <summary>Значение в блоке: заполнено одно из Text, Flag, Entries. Start и End — место в тексте.</summary>
internal sealed record ScriptValue(int Line, int Start, int End)
{
    /// <summary>Начало поля вместе с именем.</summary>
    public int From { get; init; } = Start;
    public string? Text { get; init; }
    public bool? Flag { get; init; }
    public IReadOnlyList<(string? Key, ScriptValue Value)>? Entries { get; init; }
}

/// <summary>Таблица из блока script. Разбирает только литералы Lua.</summary>
internal sealed class ScriptBlock
{
    private const int MaxDepth = 8;

    public required ScriptTable Table { get; init; }

    internal sealed record ScriptTable(int Start, IReadOnlyList<(string? Key, ScriptValue Value)> Entries);

    /// <summary>null — первый оператор файла не script { … }.</summary>
    public static ScriptBlock? Parse(string code)
    {
        var reader = new Reader(code);
        reader.SkipTrivia();
        if (reader.Word() != "script") return null;
        reader.SkipTrivia();
        var parenthesis = reader.Take('(');
        if (parenthesis) reader.SkipTrivia();
        if (reader.Peek() != '{')
        {
            if (parenthesis) throw reader.Error("script: в скобках нужна таблица { … }.");
            return null;
        }
        var table = reader.Table(0);
        if (parenthesis)
        {
            reader.SkipTrivia();
            if (!reader.Take(')')) throw reader.Error("script: не закрыта скобка «)».");
        }
        return new ScriptBlock { Table = new ScriptTable(table.Start, table.Entries!) };
    }

    /// <summary>Позиция после «,» или «;», которая идёт за значением, или null.</summary>
    public static int? AfterSeparator(string code, int end)
    {
        var reader = new Reader(code, end);
        reader.SkipTrivia();
        return reader.Take(',') || reader.Take(';') ? reader.Position : null;
    }

    private sealed class Reader(string code, int origin = 0)
    {
        private int pos = origin;

        public int Position => pos;

        public char Peek() => pos < code.Length ? code[pos] : '\0';

        private char At(int index) => index < code.Length ? code[index] : '\0';

        public bool Take(char c)
        {
            if (Peek() != c) return false;
            pos++;
            return true;
        }

        private int LineOf(int index)
        {
            var line = 1;
            for (var i = 0; i < index && i < code.Length; i++)
                if (code[i] == '\n') line++;
            return line;
        }

        public ScriptBlockException Error(string message) => ErrorAt(pos, message);

        private ScriptBlockException ErrorAt(int index, string message) => new(LineOf(index), message);

        /// <summary>Пробелы и комментарии, в том числе многострочные.</summary>
        public void SkipTrivia()
        {
            while (pos < code.Length)
            {
                if (char.IsWhiteSpace(code[pos]) || code[pos] == '\uFEFF')
                {
                    pos++;
                    continue;
                }
                if (code[pos] != '-' || At(pos + 1) != '-') return;
                var start = pos;
                pos += 2;
                if (Peek() == '[' && LongLevel() is { } level)
                {
                    if (LongText(level) is null) throw ErrorAt(start, "не закрыт многострочный комментарий.");
                    continue;
                }
                while (pos < code.Length && code[pos] != '\n') pos++;
            }
        }

        public string Word()
        {
            var start = pos;
            if (!char.IsAsciiLetter(Peek()) && Peek() != '_') return "";
            while (char.IsAsciiLetterOrDigit(Peek()) || Peek() == '_') pos++;
            return code[start..pos];
        }

        public ScriptValue Table(int depth)
        {
            var start = pos;
            if (depth > MaxDepth) throw Error("script: слишком глубокая вложенность.");
            pos++; // {
            var entries = new List<(string? Key, ScriptValue Value)>();
            while (true)
            {
                SkipTrivia();
                if (pos >= code.Length) throw ErrorAt(start, "script: не закрыта скобка «}».");
                if (Take('}')) break;
                entries.Add(Entry(depth));
                SkipTrivia();
                if (Take(',') || Take(';') || Peek() == '}') continue;
                if (pos >= code.Length) throw ErrorAt(start, "script: не закрыта скобка «}».");
                throw Error("script: нужна запятая или «}». В блоке допустимы только значения, без вычислений.");
            }
            return new ScriptValue(LineOf(start), start, pos) { Entries = entries };
        }

        private (string? Key, ScriptValue Value) Entry(int depth)
        {
            var start = pos;
            string? key = null;
            if (Peek() == '[' && LongLevel() is null)
            {
                pos++;
                SkipTrivia();
                key = Value(depth).Text ?? throw ErrorAt(start, "script: имя поля — строка.");
                SkipTrivia();
                if (!Take(']')) throw Error("script: не закрыта скобка «]».");
                SkipTrivia();
                if (Peek() != '=') throw Error($"script.{key}: нужно «=».");
            }
            else if (Word() is { Length: > 0 } word)
            {
                SkipTrivia();
                if (Peek() == '=' && At(pos + 1) != '=') key = word;
                else pos = start;
            }
            if (key is null) return (null, Value(depth) with { From = start });
            pos++; // =
            SkipTrivia();
            return (key, Value(depth) with { From = start });
        }

        private ScriptValue Value(int depth)
        {
            var start = pos;
            var c = Peek();
            if (c == '{') return Table(depth + 1);
            if (c is '"' or '\'')
            {
                var text = Quoted();
                return new ScriptValue(LineOf(start), start, pos) { Text = text };
            }
            if (c == '[' && LongLevel() is { } level)
            {
                var text = LongText(level) ?? throw ErrorAt(start, "script: не закрыта строка.");
                return new ScriptValue(LineOf(start), start, pos) { Text = text };
            }
            var word = Word();
            if (word is "true" or "false") return new ScriptValue(LineOf(start), start, pos) { Flag = word == "true" };
            throw ErrorAt(start, "script: допустимы только значения — строка, true, false или список строк.");
        }

        private string Quoted()
        {
            var start = pos;
            var quote = code[pos++];
            var sb = new System.Text.StringBuilder();
            while (true)
            {
                if (pos >= code.Length || code[pos] is '\n' or '\r') throw ErrorAt(start, "script: не закрыта строка.");
                var c = code[pos++];
                if (c == quote) return sb.ToString();
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                var escaped = At(pos++);
                sb.Append(escaped switch
                {
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    '\\' or '"' or '\'' => escaped,
                    _ => throw ErrorAt(start, "script: в строке допустимы \\n, \\t, \\r, \\\\, \\\" и \\'. Остальные символы пишите как есть."),
                });
            }
        }

        /// <summary>Уровень длинной скобки «[[», «[=[» в текущей позиции или null. Позицию не меняет.</summary>
        private int? LongLevel()
        {
            var i = pos + 1;
            while (At(i) == '=') i++;
            return At(i) == '[' ? i - pos - 1 : null;
        }

        private string? LongText(int level)
        {
            var from = pos + level + 2;
            var close = "]" + new string('=', level) + "]";
            var end = code.IndexOf(close, Math.Min(from, code.Length), StringComparison.Ordinal);
            if (end < 0) return null;
            pos = end + close.Length;
            var text = code[from..end];
            return text.StartsWith("\r\n", StringComparison.Ordinal) ? text[2..] : text.StartsWith('\n') ? text[1..] : text;
        }
    }
}
