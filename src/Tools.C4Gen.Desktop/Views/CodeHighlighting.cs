using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using ICSharpCode.AvalonEdit.Rendering;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>
/// Подсветка кода в шаблоне и в предпросмотре файла для тёмной темы. Это только вид: ключевые слова, строки, комментарии.
/// Язык с незнакомым расширением показывается без ключевых слов.
/// </summary>
internal static class CodeHighlighting
{
    private const string CSharp = "abstract as async await base bool break byte case catch char class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach get global if implicit in init int interface internal is lock long namespace new not null object operator or out override params partial private protected public readonly record ref required return sbyte sealed set short sizeof static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while with yield";
    private const string TypeScript = "abstract any as async await boolean break case catch class const continue debugger declare default delete do else enum export extends false finally for from function get if implements import in infer instanceof interface is keyof let namespace never new null number object of private protected public readonly return satisfies set static string super switch symbol this throw true try type typeof undefined unique unknown var void while yield";

    private static readonly Dictionary<string, IHighlightingDefinition> Cache = [];

    /// <param name="file">Имя файла; у структуры окончание .tpl не считается.</param>
    public static IHighlightingDefinition For(string file)
    {
        if (file.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)) file = file[..^4];
        var language = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".cs" => "cs",
            ".ts" or ".tsx" => "ts",
            _ => "",
        };
        if (Cache.TryGetValue(language, out var ready)) return ready;
        using var reader = XmlReader.Create(new StringReader(Xshd(language)));
        return Cache[language] = HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }

    private static string Xshd(string language)
    {
        var words = (language == "cs" ? CSharp : language == "ts" ? TypeScript : "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var comments = language.Length == 0 ? "" : """
            <Span color="Comment" begin="//" />
            <Span color="Comment" multiline="true" begin="/\*" end="\*/" />
            """;
        var template = language != "ts" ? "" : """<Span color="String" multiline="true"><Begin>`</Begin><End>`</End><RuleSet><Span begin="\\" end="." /></RuleSet></Span>""";
        var keywords = words.Length == 0 ? "" : $"<Keywords color=\"Keyword\">{string.Concat(words.Select(w => $"<Word>{w}</Word>"))}</Keywords>";
        return $"""
            <SyntaxDefinition name="c4gen {language}" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
              <Color name="Comment" foreground="#8A8F98" fontStyle="italic" />
              <Color name="String" foreground="#A5D6A7" />
              <Color name="Keyword" foreground="#CFBCFF" fontWeight="bold" />
              <Color name="Number" foreground="#FFB74D" />
              <RuleSet>
                {comments}
                <Span color="String"><Begin>"</Begin><End>"</End><RuleSet><Span begin="\\" end="." /></RuleSet></Span>
                <Span color="String"><Begin>'</Begin><End>'</End><RuleSet><Span begin="\\" end="." /></RuleSet></Span>
                {template}
                {keywords}
                <Rule color="Number">\b[0-9][0-9_]*(\.[0-9]+)?</Rule>
              </RuleSet>
            </SyntaxDefinition>
            """;
    }
}

/// <summary>Места шаблона {{имя}} и {{...место}} видны и внутри строк, и внутри комментариев.</summary>
internal sealed partial class TemplateMarks : DocumentColorizingTransformer
{
    private static readonly Brush Text = Frozen(Color.FromRgb(0xFF, 0xB7, 0x4D));
    private static readonly Brush Back = Frozen(Color.FromArgb(0x26, 0xFF, 0xB7, 0x4D));

    [GeneratedRegex(@"\{\{(\.\.\.)?[\p{L}\p{Nd}_$]+\}\}")]
    private static partial Regex Mark();

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        foreach (Match mark in Mark().Matches(CurrentContext.Document.GetText(line)))
            ChangeLinePart(line.Offset + mark.Index, line.Offset + mark.Index + mark.Length, part =>
            {
                part.TextRunProperties.SetForegroundBrush(Text);
                part.TextRunProperties.SetBackgroundBrush(Back);
            });
    }
}
