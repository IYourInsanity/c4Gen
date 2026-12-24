using System.Collections.Immutable;
using Names = System.Collections.Immutable.ImmutableDictionary<string, string>;

namespace Tools.C4Gen.Templates;

public static class TemplateMatcher
{
    public static TemplateMatch Match(string template, string source, LanguageProfile profile, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var pattern = new TemplateLexer(template, profile, true, ct).Read();
        return Match(pattern, source, profile, ct);
    }

    internal static TemplateMatch Match(List<Token> pattern, string source, LanguageProfile profile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Match(pattern, new TemplateLexer(source, profile, false, ct).Read(), ct);
    }

    internal static TemplateMatch Match(List<Token> pattern, List<Token> tokens, CancellationToken ct)
    {
        return new Search(pattern, tokens, ct).Run();
    }

    // Части нужны только для выдачи. На продолжение поиска влияют только позиции и значения имён.
    private sealed record Part(string Name, int From, int To, Part? Previous);
    private readonly record struct State(int P, int S, Names Names, Part? Parts, int From, int Matched);

    private sealed class Search(List<Token> pattern, List<Token> input, CancellationToken ct)
    {
        private readonly Stack<State> pending = new();
        private readonly HashSet<(int, int, Names)> visited = [];
        private readonly Dictionary<(Names, string, string), Names> bindings = [];
        private readonly int[] next = BalancedSteps(input, ct);
        private (int Matched, int Pattern, int Source) best = (-1, -1, -1);
        private TemplateMismatch? mismatch;
        // Ограничиваем и число переходов, и суммарный размер пробных подстрок.
        // Два соседних имени в длинном слове иначе порождают квадратичный объём копирования.
        private int remaining = 2_000_000;
        private int captureBudget = 8_000_000;

        private void Step()
        {
            ct.ThrowIfCancellationRequested();
            if (--remaining < 0) throw new InvalidOperationException("Превышен предел перебора шаблона");
        }

        public TemplateMatch Run()
        {
            pending.Push(new(0, 0, Names.Empty, null, 0, 0));
            while (pending.TryPop(out var state))
            {
                Step();
                var (p, s, names, parts, from, matched) = state;
                var expected = pattern[p];
                var actual = input[s];
                if (expected.Gap is { } gap)
                {
                    if (!visited.Add((p, s, names))) continue;
                    // LIFO: сначала пустой фрагмент, затем ещё одна лексема или целый блок.
                    if (next[s] > s) pending.Push(state with { S = next[s] });
                    pending.Push(new(p + 1, s, names, new(gap, from, s, parts), s, matched));
                    continue;
                }

                if (expected.Text.Length == 0 && actual.Text.Length == 0)
                    return Result(names, parts);

                if (expected.Text.Contains("{{", StringComparison.Ordinal))
                {
                    int before = pending.Count;
                    foreach (var bound in Bind(expected.Text, actual.Text, names))
                        pending.Push(new(p + 1, s + 1, bound, parts, s + 1, s + 1));
                    if (pending.Count != before) continue;
                }
                else if (expected.Text == actual.Text)
                {
                    pending.Push(new(p + 1, s + 1, names, parts, s + 1, s + 1));
                    continue;
                }

                // Пропуск до конца файла сам по себе не означает прогресса.
                var progress = (matched, p, s);
                if (progress.CompareTo(best) <= 0) continue;
                best = progress;
                string want = expected.Text;
                foreach (var pair in names) want = want.Replace("{{" + pair.Key + "}}", pair.Value);
                mismatch = new(actual.Line, Display(want), Display(actual.Text));
            }
            return new(Names.Empty, ImmutableDictionary<string, TextSpan>.Empty, mismatch);
        }

        private static string Display(string text) => text switch
        {
            "" => "конец файла", TemplateLexer.In => "отступ", TemplateLexer.Out => "конец блока",
            "\0bad-indent" => "неверный отступ", _ => text
        };

        private TemplateMatch Result(Names names, Part? part)
        {
            var spans = new Dictionary<string, TextSpan>();
            for (; part != null; part = part.Previous)
            {
                var start = input[part.From];
                int end = part.From == part.To ? start.Start : input[part.To - 1].End;
                spans[part.Name] = new(start.Start, end - start.Start, start.Line);
            }
            return new(names, spans, null);
        }

        // Имя занимает непустую часть слова, в том числе внутри строкового литерала.
        private IEnumerable<Names> Bind(string mask, string value, Names initial)
        {
            var work = new Stack<(int P, int S, Names Names)>();
            work.Push((0, 0, initial));
            while (work.TryPop(out var item))
            {
                Step();
                var (p, s, names) = item;
                int marker = mask.IndexOf("{{", p, StringComparison.Ordinal);
                if (marker < 0)
                {
                    if (mask.AsSpan(p).SequenceEqual(value.AsSpan(s))) yield return names;
                    continue;
                }
                if (!value.AsSpan(s).StartsWith(mask.AsSpan(p, marker - p), StringComparison.Ordinal)) continue;
                s += marker - p;
                int end = mask.IndexOf("}}", marker + 2, StringComparison.Ordinal);
                if (end <= marker + 2) throw new FormatException($"Ошибка в имени шаблона: {mask}");
                string key = mask[(marker + 2)..end];
                if (!key.All(TemplateLexer.Word)) throw new FormatException($"Ошибка в имени шаблона: {key}");
                p = end + 2;
                if (names.TryGetValue(key, out var known))
                {
                    if (value.AsSpan(s).StartsWith(known, StringComparison.Ordinal))
                        work.Push((p, s + known.Length, names));
                    continue;
                }

                int limit = s;
                while (limit < value.Length && TemplateLexer.Word(value[limit]))
                {
                    if ((limit & 4095) == 0) ct.ThrowIfCancellationRequested();
                    limit++;
                }
                int following = mask.IndexOf("{{", p, StringComparison.Ordinal);
                int tail = (following < 0 ? mask.Length : following) - p;
                int min = following < 0 ? value.Length - tail : s + 1;
                for (int i = Math.Max(min, s + 1); i <= limit; i++)
                {
                    Step();
                    if (!value.AsSpan(i).StartsWith(mask.AsSpan(p, tail), StringComparison.Ordinal)) continue;
                    captureBudget -= i - s;
                    if (captureBudget < 0 || bindings.Count >= 100_000)
                        throw new InvalidOperationException("Превышен предел перебора имён шаблона");
                    string captured = value[s..i];
                    var id = (names, key, captured);
                    if (!bindings.TryGetValue(id, out var bound))
                        bindings[id] = bound = names.Add(key, captured);
                    work.Push((p, i, bound));
                    if (following < 0) break;
                }
            }
        }
    }

    private static int[] BalancedSteps(List<Token> tokens, CancellationToken ct)
    {
        var next = new int[tokens.Count];
        var stack = new Stack<(int Index, string Close)>();
        for (int i = 0; i < tokens.Count - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            switch (tokens[i].Text)
            {
                case "(": stack.Push((i, ")")); break;
                case "[": stack.Push((i, "]")); break;
                case "{": stack.Push((i, "}")); break;
                case TemplateLexer.In: stack.Push((i, TemplateLexer.Out)); break;
                case ")" or "]" or "}" or TemplateLexer.Out:
                    if (stack.TryPop(out var open) && open.Close == tokens[i].Text) next[open.Index] = i + 1;
                    else stack.Clear();
                    break;
                default: next[i] = i + 1; break;
            }
        }
        return next;
    }
}
