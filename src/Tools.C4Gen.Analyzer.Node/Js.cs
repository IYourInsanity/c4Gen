using System.Text;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Analyzer.Node;

/// <summary>
/// Разбор исходников JS/TS без парсера: комментарии гасятся пробелами (строки и номера строк сохраняются), строки
/// и шаблонные строки читаются целиком, в .vue/.svelte берётся только &lt;script&gt;. Этого хватает, чтобы найти вызовы API
/// и маршруты; регулярные выражения JS не распознаются (в редких случаях дают лишнее совпадение).
/// </summary>
internal sealed partial class JsText
{
    private readonly int[] lineStarts;

    public string Text { get; }

    private JsText(string text)
    {
        Text = text;
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') starts.Add(i + 1);
        lineStarts = starts.ToArray();
    }

    /// <summary>Текст файла для поиска: без комментариев, у .vue/.svelte/.html — только содержимое &lt;script&gt;.</summary>
    public static JsText Load(string path, string text)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".vue" or ".svelte" or ".html" or ".astro") text = ScriptsOnly(text);
        return new JsText(MaskComments(text));
    }

    public static JsText FromCode(string code) => new(MaskComments(code));

    /// <summary>Номер строки (с 1) по позиции.</summary>
    public int LineOf(int index)
    {
        var found = Array.BinarySearch(lineStarts, index);
        return (found >= 0 ? found : ~found - 1) + 1;
    }

    /// <summary>Комментарии // и /* */ → пробелы; переводы строк остаются, строки и шаблоны не трогаются.</summary>
    internal static string MaskComments(string text)
    {
        var chars = text.ToCharArray();
        var n = chars.Length;
        var i = 0;
        while (i < n)
        {
            var c = chars[i];
            if (c == '/' && i + 1 < n && chars[i + 1] == '/')
            {
                while (i < n && chars[i] != '\n') chars[i++] = ' ';
                continue;
            }
            if (c == '/' && i + 1 < n && chars[i + 1] == '*')
            {
                chars[i++] = ' ';
                chars[i++] = ' ';
                while (i < n && !(chars[i] == '*' && i + 1 < n && chars[i + 1] == '/'))
                {
                    if (chars[i] != '\n') chars[i] = ' ';
                    i++;
                }
                if (i < n) chars[i++] = ' ';
                if (i < n) chars[i++] = ' ';
                continue;
            }
            if (c is '\'' or '"')
            {
                i = SkipString(chars, i);
                continue;
            }
            if (c == '`')
            {
                i = SkipTemplate(chars, i);
                continue;
            }
            i++;
        }
        return new string(chars);
    }

    private static int SkipString(ReadOnlySpan<char> chars, int i)
    {
        var quote = chars[i++];
        while (i < chars.Length)
        {
            var c = chars[i];
            if (c == '\\') i += 2;
            else if (c == quote) return i + 1;
            else if (c == '\n') return i; // незакрытая строка (апостроф в тексте разметки) — до конца строки
            else i++;
        }
        return i;
    }

    private static int SkipTemplate(ReadOnlySpan<char> chars, int i)
    {
        i++;
        while (i < chars.Length)
        {
            var c = chars[i];
            if (c == '\\')
            {
                i += 2;
                continue;
            }
            if (c == '`') return i + 1;
            if (c == '$' && i + 1 < chars.Length && chars[i + 1] == '{')
            {
                i += 2;
                var depth = 1;
                while (i < chars.Length && depth > 0)
                {
                    var e = chars[i];
                    if (e == '{') depth++;
                    else if (e == '}') depth--;
                    if (depth == 0) break;
                    if (e is '\'' or '"') i = SkipString(chars, i);
                    else if (e == '`') i = SkipTemplate(chars, i);
                    else i++;
                }
                i++;
                continue;
            }
            i++;
        }
        return i;
    }

    /// <summary>Всё вне &lt;script&gt;…&lt;/script&gt; — пробелами (переводы строк сохраняются).</summary>
    private static string ScriptsOnly(string text)
    {
        var sb = new StringBuilder(text.Length);
        var position = 0;
        foreach (Match m in ScriptBlock().Matches(text))
        {
            Blank(sb, text, position, m.Groups["code"].Index);
            sb.Append(m.Groups["code"].Value);
            position = m.Groups["code"].Index + m.Groups["code"].Length;
        }
        Blank(sb, text, position, text.Length);
        return sb.ToString();
    }

    private static void Blank(StringBuilder sb, string text, int from, int to)
    {
        for (var i = from; i < to; i++) sb.Append(text[i] == '\n' ? '\n' : ' ');
    }

    /// <summary>
    /// Строковый литерал с позиции <paramref name="start"/> (кавычка или `): содержимое без кавычек (у шаблона — с ${…})
    /// и позиция после него. Не литерал — null.
    /// </summary>
    public (string Content, int End)? LiteralAt(int start)
    {
        if (start >= Text.Length || Text[start] is not ('\'' or '"' or '`')) return null;
        var span = Text.AsSpan();
        var end = Text[start] == '`' ? SkipTemplate(span, start) : SkipString(span, start);
        if (end - start < 2 || end > Text.Length || Text[end - 1] != Text[start]) return null;
        return (Text.Substring(start + 1, end - start - 2), end);
    }

    /// <summary>Позиция закрывающей скобки для открывающей в <paramref name="open"/> (строки учитываются); не нашлась — -1.</summary>
    public int MatchingClose(int open, int limit = 4000)
    {
        var openChar = Text[open];
        var closeChar = openChar switch { '(' => ')', '{' => '}', '[' => ']', _ => '\0' };
        if (closeChar == '\0') return -1;
        var depth = 0;
        var end = Math.Min(Text.Length, open + limit);
        for (var i = open; i < end; i++)
        {
            var c = Text[i];
            if (c is '\'' or '"' or '`')
            {
                var literal = LiteralAt(i);
                if (literal is null) continue;
                i = literal.Value.End - 1;
                continue;
            }
            if (c == openChar) depth++;
            else if (c == closeChar && --depth == 0) return i;
        }
        return -1;
    }

    public int SkipSpaces(int i)
    {
        while (i < Text.Length && char.IsWhiteSpace(Text[i])) i++;
        return i;
    }

    [GeneratedRegex(@"<script\b[^>]*>(?<code>[\s\S]*?)</script>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptBlock();
}

/// <summary>Пути API из строк кода: '/api/x/${id}' → /api/x/{x}; `${API}/x` → /x; абсолютный адрес — как есть.</summary>
internal static partial class ApiPath
{
    private static readonly string[] AssetExtensions =
        [".png", ".svg", ".jpg", ".jpeg", ".gif", ".webp", ".css", ".scss", ".less", ".ico", ".woff", ".woff2", ".ttf", ".json", ".html", ".js", ".mjs", ".ts", ".map"];

    /// <summary>Путь (/payments/{x}) или абсолютный адрес; ресурсы (картинки, стили), пустое и прочее — null.</summary>
    public static string? Normalize(string raw)
    {
        var value = Placeholder().Replace(raw.Trim(), "{x}");
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return value.Contains(' ') ? null : value;

        // `${API}/payments` → /payments: базовый адрес в начале отбрасываем
        while (value.StartsWith("{x}", StringComparison.Ordinal)) value = value[3..];
        if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal)) return null;
        if (!value.Any(c => char.IsLetter(c))) return null;
        if (value.Contains(' ') || value.Contains('\\')) return null;
        var cut = value.IndexOfAny(['?', '#']);
        if (cut > 0) value = value[..cut];
        if (AssetExtensions.Any(e => value.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return null;
        return value.Length > 1 ? value.TrimEnd('/') : value;
    }

    /// <summary>
    /// Путь из каталога endpoints: как <see cref="Normalize"/>, но допускает путь без ведущего «/» («policy/list»,
    /// `${base}policy/${id}`) — такие каталоги пишут под baseURL клиента. Нужно два и более сегмента; MIME-типы
    /// (application/json) не пути. <paramref name="relative"/> — был ли путь без «/»: базовый путь неизвестен.
    /// </summary>
    public static string? NormalizeCatalog(string raw, out bool relative)
    {
        relative = false;
        if (Normalize(raw) is { } path) return path;

        var value = Placeholder().Replace(raw.Trim(), "{x}");
        while (value.StartsWith("{x}", StringComparison.Ordinal)) value = value[3..];
        if (!RelativePath().IsMatch(value)) return null;
        var cut = value.IndexOfAny(['?', '#']);
        if (cut > 0) value = value[..cut];
        value = value.TrimEnd('/');
        var segments = value.Split('/');
        if (segments.Length < 2 || MimeTypes.Contains(segments[0])) return null;
        if (AssetExtensions.Any(e => value.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return null;
        relative = true;
        return "/" + value;
    }

    private static readonly HashSet<string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
        { "application", "text", "image", "audio", "video", "multipart", "font", "message", "model" };

    public static bool IsAbsolute(string value) => value.Contains("://", StringComparison.Ordinal);

    /// <summary>Хост абсолютного адреса без порта: https://api.acme.example:8443/x → api.acme.example.</summary>
    public static string? Host(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal);
        if (start < 0) return null;
        var rest = url[(start + 3)..];
        var end = rest.IndexOfAny(['/', ':', '?', '#']);
        var host = end < 0 ? rest : rest[..end];
        return host.Length == 0 || host.Contains('{') ? null : host.ToLowerInvariant();
    }

    [GeneratedRegex(@"\$\{[^}]*\}")]
    private static partial Regex Placeholder();

    /// <summary>«policy/list», «policy/{x}/documents?x=1»: начинается с буквы, сегменты — слова, дефисы и подстановки.</summary>
    [GeneratedRegex(@"^[A-Za-z][\w\-]*(/(\{x\}|[\w\-.]+))+/?([?#].*)?$")]
    private static partial Regex RelativePath();
}

/// <summary>Маски путей: * — внутри сегмента, ** — любые сегменты; без учёта регистра.</summary>
internal static class PathGlob
{
    private static readonly Dictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static bool IsMatch(string relativePath, string pattern)
    {
        Regex? regex;
        lock (Cache)
        {
            if (!Cache.TryGetValue(pattern, out regex))
                Cache[pattern] = regex = new Regex("^" + ToRegex(pattern.Replace('\\', '/').TrimStart('.', '/')) + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        return regex.IsMatch(relativePath.Replace('\\', '/'));
    }

    public static bool Any(string relativePath, IEnumerable<string> patterns) => patterns.Any(p => IsMatch(relativePath, p));

    private static string ToRegex(string pattern)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                // «**/» — ноль или больше сегментов; «**» в конце — всё
                if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                {
                    sb.Append("(?:.*/)?");
                    i += 2;
                }
                else
                {
                    sb.Append(".*");
                    i++;
                }
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }
}
