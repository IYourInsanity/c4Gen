using System.IO;
using System.Security;
using System.Text;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>Подсветка Lua для тёмной темы; функции API правил — отдельным цветом (список — из RulesApi).</summary>
public static class LuaHighlighting
{
    private static IHighlightingDefinition? cached;

    private static readonly string[] Keywords =
    [
        "and", "break", "do", "else", "elseif", "end", "for", "function", "goto", "if", "in", "local", "not", "or", "repeat", "return", "then", "until", "while",
    ];

    private static readonly string[] Builtins =
    [
        "ipairs", "pairs", "next", "type", "tostring", "tonumber", "select", "error", "assert", "pcall", "xpcall", "setmetatable", "getmetatable",
        "rawget", "rawset", "rawequal", "rawlen", "string", "table", "math", "bit32",
    ];

    public static IHighlightingDefinition Get()
    {
        if (cached is not null) return cached;
        using var reader = XmlReader.Create(new StringReader(Xshd()));
        cached = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        return cached;
    }

    private static string Words(IEnumerable<string> words) =>
        string.Concat(words.Distinct(StringComparer.Ordinal).Select(w => $"<Word>{SecurityElement.Escape(w)}</Word>"));

    private static string Xshd()
    {
        var api = RulesApi.Functions.Where(f => f.Owner is null).Select(f => f.Name).Append("facts");
        var sb = new StringBuilder();
        sb.Append("""
            <SyntaxDefinition name="Lua (c4gen)" extensions=".lua" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
              <Color name="Comment" foreground="#8A8F98" fontStyle="italic" />
              <Color name="String" foreground="#A5D6A7" />
              <Color name="Keyword" foreground="#CFBCFF" fontWeight="bold" />
              <Color name="Constant" foreground="#FFB74D" />
              <Color name="Number" foreground="#FFB74D" />
              <Color name="Api" foreground="#4DD0E1" fontWeight="bold" />
              <Color name="Builtin" foreground="#90CAF9" />
              <RuleSet>
                <Span color="Comment" multiline="true" begin="--\[\[" end="\]\]" />
                <Span color="Comment" multiline="true" begin="--\[=\[" end="\]=\]" />
                <Span color="Comment" begin="--" />
                <Span color="String" multiline="true" begin="\[\[" end="\]\]" />
                <Span color="String" multiline="true" begin="\[=\[" end="\]=\]" />
                <Span color="String">
                  <Begin>"</Begin>
                  <End>"</End>
                  <RuleSet><Span begin="\\" end="." /></RuleSet>
                </Span>
                <Span color="String">
                  <Begin>'</Begin>
                  <End>'</End>
                  <RuleSet><Span begin="\\" end="." /></RuleSet>
                </Span>
            """);
        sb.Append($"<Keywords color=\"Keyword\">{Words(Keywords)}</Keywords>");
        sb.Append($"<Keywords color=\"Constant\">{Words(["nil", "true", "false"])}</Keywords>");
        sb.Append($"<Keywords color=\"Api\">{Words(api)}</Keywords>");
        sb.Append($"<Keywords color=\"Builtin\">{Words(Builtins)}</Keywords>");
        sb.Append("""
                <Rule color="Number">\b0[xX][0-9a-fA-F]+|\b[0-9]+(\.[0-9]+)?([eE][+-]?[0-9]+)?</Rule>
              </RuleSet>
            </SyntaxDefinition>
            """);
        return sb.ToString();
    }
}

/// <summary>
/// Автодополнение API правил: «facts.» — виды фактов, «:» — методы выборок и элементов, Ctrl+Пробел — функции.
/// Описания — из RulesApi (тот же источник, что c4gen.d.lua и справка).
/// </summary>
public static class RuleCompletion
{
    private sealed class Item(string text, string description, double priority = 0) : ICompletionData
    {
        public ImageSource? Image => null;
        public string Text { get; } = text;
        public object Content => Text;
        public object Description { get; } = description;
        public double Priority { get; } = priority;

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs) =>
            textArea.Document.Replace(completionSegment, Text);
    }

    /// <summary>Подсказка: сигнатура, описание и пример.</summary>
    private static string Describe(ApiFunction f) =>
        Signature(f) + "\n" + f.Doc + (RulesApi.ExampleOf(f) is { } example ? "\n\nПример:\n" + example : "");

    private static string Signature(ApiFunction f) =>
        $"{(f.Owner is null ? "" : ":")}{f.Name}({string.Join(", ", f.Params.Select(p => p.Name))})" + (f.Returns is null ? "" : $" → {f.Returns}");

    private static IEnumerable<ICompletionData> Globals() =>
        RulesApi.Functions.Where(f => f.Owner is null)
            .Select(f => (ICompletionData)new Item(f.Name, Describe(f)))
            .Append(new Item("facts", "facts.<вид> — факты анализаторов: grpc_client, grpc_server, http_client…"));

    private static IEnumerable<ICompletionData> FactKinds() =>
        RulesApi.FactKinds.Select(k => (ICompletionData)new Item(k.Field, $"{k.Kind}: {k.Doc}"))
            .Append(new Item("all", "все факты", -1));

    private static IEnumerable<ICompletionData> Methods() =>
        RulesApi.Functions.Where(f => f.Owner is not null)
            .GroupBy(f => f.Name)
            .Select(g => (ICompletionData)new Item(g.Key, string.Join("\n\n", g.Select(f => $"{f.Owner}: {Describe(f)}"))));

    public static void Attach(TextEditor editor)
    {
        CompletionWindow? window = null;

        void Show(IEnumerable<ICompletionData> items, int start, string prefix = "")
        {
            window?.Close();
            var w = new CompletionWindow(editor.TextArea) { StartOffset = start, MinWidth = 260 };
            foreach (var item in items.OrderBy(i => i.Text, StringComparer.Ordinal)) w.CompletionList.CompletionData.Add(item);
            w.Closed += (_, _) => window = null;
            window = w;
            w.Show();
            if (prefix.Length > 0) w.CompletionList.SelectItem(prefix);
        }

        string WordBefore(int offset)
        {
            var doc = editor.Document;
            var end = offset;
            var start = end;
            while (start > 0 && IsWord(doc.GetCharAt(start - 1))) start--;
            return doc.GetText(start, end - start);
        }

        editor.TextArea.TextEntered += (_, e) =>
        {
            var caret = editor.CaretOffset;
            if (e.Text == "." && WordBefore(caret - 1) == "facts") Show(FactKinds(), caret);
            else if (e.Text == ":" && caret >= 2 && (IsWord(editor.Document.GetCharAt(caret - 2)) || editor.Document.GetCharAt(caret - 2) is ')' or '"'))
                Show(Methods(), caret);
        };
        editor.TextArea.TextEntering += (_, e) =>
        {
            // не буква — вставить выбранное и продолжить ввод
            if (window is not null && e.Text.Length > 0 && !IsWord(e.Text[0])) window.CompletionList.RequestInsertion(e);
        };
        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Space || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            e.Handled = true;
            var caret = editor.CaretOffset;
            var prefix = WordBefore(caret);
            var start = caret - prefix.Length;
            var before = start > 0 ? editor.Document.GetCharAt(start - 1) : ' ';
            var items = before == '.' && WordBefore(start - 1) == "facts" ? FactKinds() : before == ':' ? Methods() : Globals();
            Show(items, start, prefix);
        };
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';
}

internal sealed class RuleErrorHighlight(Func<int> lineNumber) : ICSharpCode.AvalonEdit.Rendering.DocumentColorizingTransformer
{
    protected override void ColorizeLine(DocumentLine line)
    {
        if (line.LineNumber == lineNumber() && line.Length > 0)
            ChangeLinePart(line.Offset, line.EndOffset,
                part => part.TextRunProperties.SetBackgroundBrush(Brushes.DarkRed));
    }
}
