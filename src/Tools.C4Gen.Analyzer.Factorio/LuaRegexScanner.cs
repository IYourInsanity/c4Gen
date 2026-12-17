using System.Text;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>Что нашлось в одном Lua-файле. Line — строка в файле (с 1).</summary>
public sealed class LuaFacts
{
    public List<(string Module, int Line)> Requires { get; } = [];
    /// <summary>data:extend — объявленные прототипы «тип/имя».</summary>
    public List<(string Prototype, int Line)> Defines { get; } = [];
    /// <summary>data.raw["тип"]["имя"] — обращения к прототипам (правки и чтение).</summary>
    public List<(string Prototype, int Line, string Text)> RawAccess { get; } = [];
    /// <summary>remote.add_interface("имя", { функция = … }) — интерфейс и функции (пусто — таблица не разобрана).</summary>
    public List<(string Interface, List<string> Functions, int Line)> Interfaces { get; } = [];
    public List<(string Interface, string Function, int Line)> RemoteCalls { get; } = [];
    /// <summary>remote.interfaces["имя"] — проверка, что интерфейс есть.</summary>
    public HashSet<string> InterfaceGuards { get; } = new(StringComparer.Ordinal);
    /// <summary>script.active_mods["мод"], game.active_mods, mods["мод"] — проверка, что мод включён.</summary>
    public HashSet<string> ModGuards { get; } = new(StringComparer.Ordinal);
    /// <summary>script.on_event(defines.events.x), on_init, on_load, on_nth_tick…</summary>
    public List<(string Event, int Line)> Events { get; } = [];
    /// <summary>script.generate_event_name() — свои события мода.</summary>
    public List<(string Name, int Line)> CustomEvents { get; } = [];
}

/// <summary>
/// Запасной сканер Lua на регулярных выражениях: убирает комментарии (сохраняя строки) и ищет известные конструкции API.
/// Работает, если синтаксический разбор (<see cref="LuaScanner"/>) не удался. Имена из переменных не видит.
/// </summary>
public static partial class LuaRegexScanner
{
    public static LuaFacts Scan(string source)
    {
        var text = StripComments(source);
        var lineStarts = LineStarts(text);
        int LineOf(int index)
        {
            var i = lineStarts.BinarySearch(index);
            return (i >= 0 ? i : ~i - 1) + 1;
        }

        var facts = new LuaFacts();

        foreach (Match m in Require().Matches(text))
            facts.Requires.Add((m.Groups[1].Value, LineOf(m.Index)));

        foreach (Match m in Extend().Matches(text))
        {
            var open = m.Index + m.Length - 1;
            var close = Matching(text, open, '(', ')');
            var block = text[open..close];
            foreach (Match t in PrototypeType().Matches(block))
            {
                // прототипы — таблицы верхнего уровня списка: data:extend({ {…}, {…} }); вложенные (ingredients) не в счёт
                if (Depth(block, t.Index) != 2) continue;
                var (from, to) = EnclosingTable(block, t.Index);
                var name = PrototypeName().Match(block[from..to]);
                if (name.Success) facts.Defines.Add(($"{t.Groups[1].Value}/{name.Groups[1].Value}", LineOf(open + t.Index)));
            }
        }

        foreach (Match m in RawAccess().Matches(text))
        {
            var type = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            var name = m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value;
            facts.RawAccess.Add(($"{type}/{name}", LineOf(m.Index), LineText(source, lineStarts, LineOf(m.Index))));
        }

        foreach (Match m in AddInterface().Matches(text))
        {
            var functions = new List<string>();
            var after = m.Index + m.Length;
            while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
            if (after < text.Length && text[after] == '{')
            {
                var close = Matching(text, after, '{', '}');
                var body = text[(after + 1)..Math.Max(after + 1, close)];
                foreach (Match key in TableKey().Matches(body))
                    if (Depth(body, key.Index) == 0) functions.Add(key.Groups[1].Value);
            }
            facts.Interfaces.Add((m.Groups[1].Value, functions, LineOf(m.Index)));
        }

        foreach (Match m in RemoteCall().Matches(text))
            facts.RemoteCalls.Add((m.Groups[1].Value, m.Groups[2].Value, LineOf(m.Index)));
        foreach (Match m in InterfaceGuard().Matches(text))
            facts.InterfaceGuards.Add(m.Groups[1].Value);
        foreach (Match m in ModGuard().Matches(text))
            facts.ModGuards.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);

        foreach (Match m in OnEvent().Matches(text))
        {
            var line = LineOf(m.Index);
            if (m.Groups["one"].Success) facts.Events.Add((m.Groups["one"].Value, line));
            else foreach (Match e in DefinesEvent().Matches(m.Groups["many"].Value)) facts.Events.Add((e.Groups[1].Value, line));
        }
        foreach (Match m in Lifecycle().Matches(text))
            facts.Events.Add((m.Groups[1].Value, LineOf(m.Index)));
        foreach (Match m in GenerateEvent().Matches(text))
            facts.CustomEvents.Add((m.Groups[1].Value, LineOf(m.Index)));

        return facts;
    }

    /// <summary>Комментарии (--… и --[[…]], --[==[…]==]) → пробелы; строки и переводы строк на месте.</summary>
    public static string StripComments(string source)
    {
        var sb = new StringBuilder(source);
        var i = 0;
        while (i < source.Length)
        {
            var c = source[i];
            if (c is '"' or '\'')
            {
                // строка: до закрывающей кавычки, с экранированием
                var j = i + 1;
                while (j < source.Length && source[j] != c && source[j] != '\n')
                    j += source[j] == '\\' ? 2 : 1;
                i = j + 1;
                continue;
            }
            if (c == '[' && LongBracket(source, i) is { } level)
            {
                // длинная строка [[…]] — пропустить целиком
                var end = source.IndexOf("]" + new string('=', level) + "]", i + level + 2, StringComparison.Ordinal);
                i = end < 0 ? source.Length : end + level + 2;
                continue;
            }
            if (c == '-' && i + 1 < source.Length && source[i + 1] == '-')
            {
                var start = i;
                int end;
                if (i + 2 < source.Length && source[i + 2] == '[' && LongBracket(source, i + 2) is { } commentLevel)
                {
                    var close = source.IndexOf("]" + new string('=', commentLevel) + "]", i + 2 + commentLevel + 2, StringComparison.Ordinal);
                    end = close < 0 ? source.Length : close + commentLevel + 2;
                }
                else
                {
                    end = source.IndexOf('\n', i);
                    if (end < 0) end = source.Length;
                }
                for (var k = start; k < end; k++)
                    if (sb[k] != '\n' && sb[k] != '\r') sb[k] = ' ';
                i = end;
                continue;
            }
            i++;
        }
        return sb.ToString();
    }

    /// <summary>«[[» → 0, «[==[» → 2; иначе null.</summary>
    private static int? LongBracket(string s, int i)
    {
        var j = i + 1;
        while (j < s.Length && s[j] == '=') j++;
        return j < s.Length && s[j] == '[' ? j - i - 1 : null;
    }

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') starts.Add(i + 1);
        return starts;
    }

    private static string LineText(string source, List<int> starts, int line)
    {
        var start = starts[line - 1];
        var end = line < starts.Count ? starts[line] - 1 : source.Length;
        var value = source[start..Math.Max(start, end)].Trim();
        return value.Length > 120 ? value[..117] + "…" : value;
    }

    /// <summary>Индекс парной скобки (или конец текста).</summary>
    private static int Matching(string text, int open, char openChar, char closeChar)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == openChar) depth++;
            else if (text[i] == closeChar && --depth == 0) return i;
        }
        return text.Length;
    }

    /// <summary>Границы ближайшей таблицы { … }, внутри которой стоит index.</summary>
    private static (int From, int To) EnclosingTable(string text, int index)
    {
        var depth = 0;
        var from = 0;
        for (var i = index; i >= 0; i--)
        {
            if (text[i] == '}') depth++;
            else if (text[i] == '{')
            {
                if (depth == 0)
                {
                    from = i;
                    break;
                }
                depth--;
            }
        }
        var to = Matching(text, from, '{', '}');
        return (from, Math.Min(text.Length, to));
    }

    /// <summary>Глубина вложенности { } в позиции (0 — верхний уровень тела).</summary>
    private static int Depth(string text, int index)
    {
        var depth = 0;
        for (var i = 0; i < index; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}') depth--;
        }
        return depth;
    }

    [GeneratedRegex(@"\brequire\s*\(?\s*[""']([^""']+)[""']")]
    private static partial Regex Require();

    [GeneratedRegex(@"\bdata\s*:\s*extend\s*\(")]
    private static partial Regex Extend();

    [GeneratedRegex(@"\btype\s*=\s*[""']([\w-]+)[""']")]
    private static partial Regex PrototypeType();

    [GeneratedRegex(@"\bname\s*=\s*[""']([^""']+)[""']")]
    private static partial Regex PrototypeName();

    [GeneratedRegex(@"\bdata\.raw\s*(?:\[\s*[""']([\w-]+)[""']\s*\]|\.([A-Za-z_][\w]*))\s*(?:\[\s*[""']([^""']+)[""']\s*\]|\.([A-Za-z_][\w]*))")]
    private static partial Regex RawAccess();

    [GeneratedRegex(@"\bremote\.add_interface\s*\(\s*[""']([^""']+)[""']\s*,")]
    private static partial Regex AddInterface();

    // ключ таблицы: в начале тела или после запятой (а не «local x =» внутри функции)
    [GeneratedRegex(@"(?:^|[,{])\s*([A-Za-z_]\w*)\s*=(?!=)")]
    private static partial Regex TableKey();

    [GeneratedRegex(@"\bremote\.call\s*\(\s*[""']([^""']+)[""']\s*,\s*[""']([^""']+)[""']")]
    private static partial Regex RemoteCall();

    [GeneratedRegex(@"\bremote\.interfaces\s*\[\s*[""']([^""']+)[""']\s*\]")]
    private static partial Regex InterfaceGuard();

    [GeneratedRegex(@"(?:\b(?:script|game)\.active_mods|\bmods)\s*(?:\[\s*[""']([^""']+)[""']\s*\]|\.([A-Za-z_][\w]*))")]
    private static partial Regex ModGuard();

    [GeneratedRegex(@"\bscript\.on_event\s*\(\s*(?:defines\.events\.(?<one>\w+)|\{(?<many>[^}]*)\})")]
    private static partial Regex OnEvent();

    [GeneratedRegex(@"defines\.events\.(\w+)")]
    private static partial Regex DefinesEvent();

    [GeneratedRegex(@"\bscript\.(on_init|on_load|on_configuration_changed|on_nth_tick)\s*\(")]
    private static partial Regex Lifecycle();

    [GeneratedRegex(@"([A-Za-z_][\w.]*)\s*=\s*script\.generate_event_name\s*\(")]
    private static partial Regex GenerateEvent();
}
