using MoonSharp.Interpreter;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Templates;

internal sealed record TemplateRule(string Id, string? Message, string? Part, bool Forbidden,
    string[] Pattern, DynValue? Callback)
{
    internal static List<TemplateRule> Parse(DynValue rules, TemplateDefinition definition, CancellationToken ct)
    {
        var result = new List<TemplateRule>();
        if (rules.IsNil()) return result;
        foreach (var entry in QualityLua.Array(rules, "rules"))
        {
            var t = entry.Table ?? throw new ScriptRuntimeException("rules: нужна таблица правила");
            string id = QualityLua.Required(t, "id");
            if (id.IndexOfAny([':', '*', '?']) >= 0 || result.Any(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                throw new ScriptRuntimeException($"rules: недопустимый или повторный id «{id}»");
            bool forbid = !t.Get("forbid").IsNil();
            var check = t.Get("check");
            if (new[] { forbid, !t.Get("require").IsNil(), !check.IsNil() }.Count(x => x) != 1)
                throw new ScriptRuntimeException($"{id}: нужен один из forbid, require, check");
            var part = t.Get("in_part").IsNil() ? null : QualityLua.Required(t, "in_part");
            if (part != null && !definition.Pattern.Any(token => token.Gap == part))
                throw new ScriptRuntimeException($"{id}: неизвестное место «{part}»");
            if (!check.IsNil())
            {
                if (check.Type != DataType.Function || part != null)
                    throw new ScriptRuntimeException($"{id}: check ожидает функцию без in_part");
                result.Add(new(id, null, null, false, [], check));
                continue;
            }
            string text = QualityLua.Required(t, forbid ? "forbid" : "require");
            var tokens = new TemplateLexer(text, definition.Language, false, ct).Read().SkipLast(1).Select(t => t.Text).ToArray();
            if (tokens.Length == 0) throw new ScriptRuntimeException($"{id}: пустая последовательность");
            string message = t.Get("message").IsNil() ? (forbid ? "Запрещено: " : "Требуется: ") + text
                : QualityLua.Required(t, "message");
            result.Add(new(id, message, part, forbid, tokens, null));
        }
        return result;
    }

    internal (int Line, string Message)? Evaluate(TemplateDefinition template, TemplateMatch match,
        string path, string source, List<Token> tokens, CancellationToken ct)
    {
        if (Callback is not null)
        {
            var lua = Callback.Function.OwnerScript;
            var f = new Table(lua);
            foreach (var (key, name) in match.Names) f[key] = name;
            var parts = new Table(lua);
            var code = new Table(lua);
            foreach (var (key, span) in match.Parts)
            {
                parts[key] = source.Substring(span.Start, span.Length);
                code[key] = TemplateCode.Normalize(source, span, tokens, template.Language, ct);
            }
            f["parts"] = parts;
            f["code"] = code;
            f["text"] = source;
            f["path"] = path;
            var value = RuleHost.Check(lua, template.Snapshot, template.Script, template.Limits,
                Callback, DynValue.NewTable(f), ct);
            if (value.IsNil() || value.Type == DataType.Void) return null;
            if (value.Type != DataType.String) throw new FormatException("check: верните строку или nil");
            return (tokens[0].Line, value.String);
        }
        var range = Part == null ? new TextSpan(0, source.Length, 1) : match.Parts[Part];
        for (int i = 0; i <= tokens.Count - Pattern.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (tokens[i].Start < range.Start) continue;
            if (tokens[i + Pattern.Length - 1].End > range.Start + range.Length) break;
            int j = 0;
            while (j < Pattern.Length && tokens[i + j].Text == Pattern[j]) j++;
            if (j == Pattern.Length) return Forbidden ? (tokens[i].Line, Message!) : null;
        }
        return Forbidden ? null : (range.Line, Message!);
    }
}
