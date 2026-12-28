using System.Text;

namespace Tools.C4Gen.Templates;

/// <summary>Код места шаблона в едином виде: без комментариев и оформления, литералы без изменений.</summary>
internal static class TemplateCode
{
    internal static string Normalize(string source, TextSpan span, List<Token> tokens, LanguageProfile language,
        CancellationToken ct)
    {
        var code = new StringBuilder();
        var indents = new Stack<int>();
        int brackets = 0, end = span.Start + span.Length, previousEnd = span.Start;
        char last = '\0';
        foreach (var token in tokens)
        {
            ct.ThrowIfCancellationRequested();
            if (token.Start < span.Start || token.Text.Length == 0 || token.Text[0] == '\0') continue;
            if (token.End > end) break;
            if (language.Indent && indents.Count == 0) indents.Push(IndentAt(source, token.Start));
            // Со значимыми отступами перенос вне скобок завершает оператор, внутри скобок это оформление.
            if (language.Indent && brackets == 0 && code.Length > 0 &&
                source.AsSpan(previousEnd, token.Start - previousEnd).IndexOfAny('\r', '\n') >= 0)
                code.Append('\n').Append('\t', Level(indents, IndentAt(source, token.Start)));
            else if (TemplateLexer.Word(last) && TemplateLexer.Word(token.Text[0]))
                code.Append(' ');
            code.Append(token.Text);
            if (token.Text is "(" or "[" or "{") brackets++;
            else if (token.Text is ")" or "]" or "}" && brackets > 0) brackets--;
            last = token.Text[^1];
            previousEnd = token.End;
        }
        return code.ToString();
    }

    private static int IndentAt(string source, int position)
    {
        int start = position;
        while (start > 0 && source[start - 1] is not ('\r' or '\n')) start--;
        int width = 0;
        while (start + width < position && char.IsWhiteSpace(source[start + width])) width++;
        return width;
    }

    // Уровень считается от первой строки места, поэтому ширина отступа не важна.
    private static int Level(Stack<int> indents, int width)
    {
        while (indents.Count > 1 && width < indents.Peek()) indents.Pop();
        if (width > indents.Peek()) indents.Push(width);
        return indents.Count - 1;
    }
}
