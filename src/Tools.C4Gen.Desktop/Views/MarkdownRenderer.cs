using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>
/// Markdown справки → FlowDocument. Только то, что используется в Help\*.md:
/// заголовки #–###, абзацы, списки (- и 1.), блоки ``` и `код`, **жирный**, [ссылки](адрес), цитаты &gt;.
/// Ссылки c4gen:… обрабатывает окно справки (переход в приложении), остальные открываются в браузере.
/// </summary>
public static partial class MarkdownRenderer
{
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0xCA, 0xC4, 0xD0));
    private static readonly Brush CodeBackground = new SolidColorBrush(Color.FromRgb(0x16, 0x15, 0x1A));
    private static readonly Brush QuoteBackground = new SolidColorBrush(Color.FromRgb(0x2B, 0x29, 0x30));
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0xCF, 0xBC, 0xFF));

    [GeneratedRegex(@"(`[^`]+`)|(\*\*[^*]+\*\*)|(\[[^\]]+\]\([^)]+\))")]
    private static partial Regex InlinePattern();

    [GeneratedRegex(@"^(\d+)\.\s+(.*)$")]
    private static partial Regex OrderedItem();

    public static FlowDocument Render(string markdown, Action<Uri> navigate)
    {
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 14,
            PagePadding = new Thickness(28, 20, 28, 28),
            TextAlignment = TextAlignment.Left,
            LineHeight = 22,
        };

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        List? list = null;
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 10), Foreground = Muted };
            AddInlines(p.Inlines, string.Join(" ", paragraph), navigate);
            doc.Blocks.Add(p);
            paragraph.Clear();
        }

        void EndList() => list = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                EndList();
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal); i++) code.Add(lines[i]);
                doc.Blocks.Add(new Paragraph(new Run(string.Join("\n", code)))
                {
                    FontFamily = Mono,
                    FontSize = 12.5,
                    LineHeight = 19,
                    Background = CodeBackground,
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 2, 0, 12),
                });
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                EndList();
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                FlushParagraph();
                EndList();
                var level = trimmed.TakeWhile(c => c == '#').Count();
                var heading = new Paragraph
                {
                    FontSize = level switch { 1 => 26, 2 => 19, _ => 16 },
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, level == 1 ? 0 : 14, 0, 8),
                };
                AddInlines(heading.Inlines, trimmed[level..].Trim(), navigate);
                doc.Blocks.Add(heading);
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                FlushParagraph();
                EndList();
                var quote = new Paragraph { Background = QuoteBackground, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 12) };
                AddInlines(quote.Inlines, trimmed[2..], navigate);
                doc.Blocks.Add(quote);
                continue;
            }

            var ordered = OrderedItem().Match(trimmed);
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || ordered.Success)
            {
                FlushParagraph();
                var marker = ordered.Success ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc;
                if (list is null || list.MarkerStyle != marker)
                {
                    list = new List { MarkerStyle = marker, Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(22, 0, 0, 0), Foreground = Muted };
                    doc.Blocks.Add(list);
                }
                var item = new Paragraph { Margin = new Thickness(0, 0, 0, 4) };
                AddInlines(item.Inlines, ordered.Success ? ordered.Groups[2].Value : trimmed[2..], navigate);
                list.ListItems.Add(new ListItem(item));
                continue;
            }

            EndList();
            paragraph.Add(trimmed);
        }

        FlushParagraph();
        return doc;
    }

    private static void AddInlines(InlineCollection inlines, string text, Action<Uri> navigate)
    {
        var position = 0;
        foreach (Match match in InlinePattern().Matches(text))
        {
            if (match.Index > position) inlines.Add(new Run(text[position..match.Index]));
            var token = match.Value;
            if (token.StartsWith('`'))
            {
                inlines.Add(new Run(token[1..^1]) { FontFamily = Mono, FontSize = 12.5, Background = CodeBackground, Foreground = Brushes.White });
            }
            else if (token.StartsWith("**", StringComparison.Ordinal))
            {
                inlines.Add(new Bold(new Run(token[2..^2])) { Foreground = Brushes.White });
            }
            else
            {
                var close = token.IndexOf("](", StringComparison.Ordinal);
                var label = token[1..close];
                var target = token[(close + 2)..^1];
                var link = new Hyperlink(new Run(label)) { Foreground = Accent };
                if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
                {
                    link.NavigateUri = uri;
                    link.RequestNavigate += (_, e) =>
                    {
                        navigate(e.Uri);
                        e.Handled = true;
                    };
                }
                inlines.Add(link);
            }
            position = match.Index + match.Length;
        }
        if (position < text.Length) inlines.Add(new Run(text[position..]));
    }
}
