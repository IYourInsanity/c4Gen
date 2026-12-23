namespace Tools.C4Gen.Templates;

internal readonly record struct Token(string Text, int Start, int End, int Line, string? Gap = null);

internal sealed class TemplateLexer(string text, LanguageProfile profile, bool pattern, CancellationToken ct)
{
    internal const string In = "\0indent", Out = "\0dedent";
    private readonly List<Token> tokens = [];
    private readonly Stack<int> indents = new();
    private int pos, line = 1, lineStart;
    private bool Starts(string value) => text.AsSpan(pos).StartsWith(value, StringComparison.Ordinal);
    internal static bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    public List<Token> Read()
    {
        indents.Push(0);
        bool first = true;
        while (pos < text.Length)
        {
            ct.ThrowIfCancellationRequested();
            char c = text[pos];
            if (char.IsWhiteSpace(c))
            {
                if (c is '\r' or '\n') first = true;
                Advance();
                continue;
            }
            if (profile.Comment.Length > 0 && Starts(profile.Comment))
            {
                while (pos < text.Length && text[pos] is not ('\r' or '\n')) Advance();
                continue;
            }
            if (profile.BlockStart is { Length: > 0 } open && profile.BlockEnd is { Length: > 0 } close && Starts(open))
            {
                int before = line;
                pos += open.Length;
                while (pos < text.Length && !Starts(close)) Advance();
                if (pos == text.Length) throw new FormatException($"Незакрытый комментарий, строка {before}");
                pos += close.Length;
                first |= line != before;
                continue;
            }
            if (profile.Indent && first) Indentation(pos - lineStart);
            first = false;
            int start = pos, row = line;
            string? gap = null;
            if (pattern && Starts("{{...")) gap = Marker(5);
            else if (WordOrMarker() && !StringPrefix())
            {
                while (pos < text.Length && WordOrMarker())
                {
                    if (text[pos] == '{') Marker(2);
                    else Advance();
                }
            }
            else if (c == '/' && RegexAllowed()) Quoted('/', regex: true);
            else if (StringPrefix() || (profile.Strings.Contains(c) && !Apostrophe()))
                Literal();
            else pos++;
            tokens.Add(new(text[start..pos], start, pos, row, gap));
        }
        if (profile.Indent) Indentation(0);
        tokens.Add(new("", pos, pos, line)); // Сторож для пустого фрагмента и ошибки в конце файла.
        return tokens;
    }

    private bool WordOrMarker() => Word(text[pos]) || pattern && Starts("{{") && !Starts("{{...");

    private string Marker(int prefix)
    {
        pos += prefix;
        int start = pos;
        while (pos < text.Length && Word(text[pos])) Advance();
        if (start == pos || !Starts("}}")) throw new FormatException($"Ошибка в имени шаблона, строка {line}");
        var name = text[start..pos];
        pos += 2;
        return name;
    }

    private void Advance()
    {
        if ((pos & 4095) == 0) ct.ThrowIfCancellationRequested();
        char c = text[pos++];
        if (c is not ('\n' or '\r')) return;
        if (c == '\r' && pos < text.Length && text[pos] == '\n') pos++;
        line++;
        lineStart = pos;
    }

    private void Indentation(int width)
    {
        if (width > indents.Peek())
        {
            indents.Push(width);
            tokens.Add(new(In, pos, pos, line));
        }
        while (width < indents.Peek())
        {
            indents.Pop();
            tokens.Add(new(Out, pos, pos, line));
        }
        if (width != indents.Peek()) tokens.Add(new("\0bad-indent", pos, pos, line));
    }

    private bool Apostrophe() => profile.Id == "tsx" && text[pos] == '\'' &&
        pos > 0 && Word(text[pos - 1]) && pos + 1 < text.Length && Word(text[pos + 1]);

    private bool RegexAllowed() => profile.Id is "ts" or "tsx" &&
        (tokens.Count == 0 || tokens[^1].Text is "=" or "(" or "[" or "{" or ":" or "," or "return"
            or "!" or "?" or ";" or "|" or "&" || tokens.Count >= 2 && tokens[^2].Text == "=" && tokens[^1].Text == ">");

    private bool StringPrefix() => profile.Id == "cs" && (Starts("@\"") || Starts("@$\"") ||
        Starts("$@\"") || Starts("$\"") || Starts("$$") && text.AsSpan(pos).TrimStart('$').StartsWith("\""));

    private void Literal()
    {
        int start = pos;
        if (StringPrefix())
            while (text[pos] is '$' or '@') pos++;
        char quote = text[pos];
        bool verbatim = text.AsSpan(start, pos - start).Contains('@');
        if (profile.Id == "cs" && !verbatim && Starts("\"\"\""))
        {
            int begin = pos;
            while (pos < text.Length && text[pos] == '"') Advance();
            int size = pos - begin;
            if (size >= 6 && (pos == text.Length || text[pos] is ';' or ',' or ')')) return;
            while (pos < text.Length)
            {
                if (text[pos] != '"') { Advance(); continue; }
                int run = pos;
                while (pos < text.Length && text[pos] == '"') Advance();
                if (pos - run >= size) return;
            }
            throw new FormatException($"Незакрытая строка, строка {line}");
        }
        Quoted(quote, verbatim: verbatim, interpolated: text.AsSpan(start, pos - start).Contains('$'));
    }

    private void Quoted(char quote, bool regex = false, bool verbatim = false, bool interpolated = false)
    {
        int row = line;
        bool range = false;
        pos++;
        while (pos < text.Length)
        {
            char c = text[pos];
            Advance();
            if (!verbatim && c == '\\' && pos < text.Length) { Advance(); continue; }
            if (regex && c == '[') range = true;
            if (regex && c == ']') range = false;
            if (interpolated && c == '{')
            {
                if (Starts("{")) pos++;
                else Interpolation();
            }
            if (c != quote || range) continue;
            if (verbatim && Starts("\"")) { pos++; continue; }
            if (regex) while (pos < text.Length && char.IsLetter(text[pos])) Advance();
            return;
        }
        throw new FormatException($"Незакрытый литерал, строка {row}");
    }

    private void Interpolation()
    {
        int depth = 1;
        while (pos < text.Length && depth > 0)
        {
            char c = text[pos];
            if (c is '"' or '\'') { Quoted(c); continue; }
            if (c == '{') depth++;
            if (c == '}') depth--;
            Advance();
        }
    }
}
