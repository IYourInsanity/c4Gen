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
public sealed record ScriptHeaderResult(ScriptHeader Header, IReadOnlyList<ScriptProblem> Problems, bool Found);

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

    private static ScriptRun DefaultRun(ScriptType type) => type == ScriptType.Check ? ScriptRun.Analyze : Allowed(type);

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
            return new ScriptHeaderResult(Default(title), new[] { new ScriptProblem(ex.Line, ex.Message) }, Found: true);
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
            problems.OrderBy(p => p.Line).ToList(), Found: true);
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

/// <summary>Точечная правка метаданных в тексте скрипта: остальной текст, комментарии и отступы не меняются.</summary>
public static class ScriptHeaderWriter
{
    /// <summary>
    /// Поставить enabled. Поля нет — добавляется первым в блок; блока нет — короткий блок после первого комментария.
    /// null — блок не разобран, править его вслепую нельзя.
    /// </summary>
    public static string? SetEnabled(string code, bool enabled)
    {
        ScriptBlock? block;
        try
        {
            block = ScriptBlock.Parse(code);
        }
        catch (ScriptBlockException)
        {
            return null;
        }
        var literal = enabled ? "true" : "false";
        var newLine = code.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (block is null)
        {
            if (enabled) return code;
            var at = code.StartsWith('\uFEFF') ? 1 : 0;
            var end = code.IndexOf('\n', at);
            var firstLine = (end < 0 ? code[at..] : code[at..end]).TrimStart();
            var line = $"script {{ enabled = {literal} }}{newLine}";
            if (!firstLine.StartsWith("--", StringComparison.Ordinal) || firstLine.StartsWith("--[", StringComparison.Ordinal))
                return code.Insert(at, line);
            return end < 0 ? code + newLine + line : code.Insert(end + 1, line);
        }

        var found = block.Table.Entries.FirstOrDefault(e => e.Key == "enabled").Value;
        if (found is not null) return code[..found.Start] + literal + code[found.End..];

        var open = block.Table.Start + 1;
        var rest = open;
        while (rest < code.Length && code[rest] is ' ' or '\t' or '\r') rest++;
        if (rest >= code.Length || code[rest] != '\n') return code.Insert(open, $" enabled = {literal},");
        var indentEnd = rest + 1;
        while (indentEnd < code.Length && code[indentEnd] is ' ' or '\t') indentEnd++;
        var indent = indentEnd < code.Length && code[indentEnd] is not ('}' or '\r' or '\n') ? code[(rest + 1)..indentEnd] : "  ";
        return code.Insert(rest + 1, $"{indent}enabled = {literal},{newLine}");
    }
}

internal sealed class ScriptBlockException(int line, string message) : Exception(message)
{
    public int Line { get; } = line;
}

/// <summary>Значение в блоке: заполнено одно из Text, Flag, Entries. Start и End — место в тексте.</summary>
internal sealed record ScriptValue(int Line, int Start, int End)
{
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

    private sealed class Reader(string code)
    {
        private int pos;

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
            if (key is null) return (null, Value(depth));
            pos++; // =
            SkipTrivia();
            return (key, Value(depth));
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
