using MoonSharp.Interpreter;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Quality;
using Tools.C4Gen.Rules;
using ScriptFile = Tools.C4Gen.Rules.RuleRunner.RuleFileInfo;

namespace Tools.C4Gen.Templates;

internal sealed class TemplateQuality(C4GenConfig config, string root, List<string> notes,
    List<string> unavailable, Func<RuleSnapshot>? collect)
{
    private readonly RuleLimits limits = RuleRunner.Limits(config.Rules);
    private readonly List<ScriptFile> files = config.Rules.Enabled
        ? RuleRunner.ListFiles(config.Rules, string.IsNullOrEmpty(config.BaseDirectory) ? root : config.BaseDirectory, root) : [];
    private readonly Dictionary<string, QualityRule> catalog = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Finding> findings = [];
    private RuleSnapshot? snapshot;
    private RuleFile? draft;
    private RuleFile? structure;

    internal static void Preview(C4GenConfig config, string root, ScriptFile selected, RuleFile draft,
        RuleFile? structure, Func<RuleSnapshot> collect, RuleFileResult result, CancellationToken ct)
    {
        var notes = new List<string>();
        var q = new TemplateQuality(config, root, notes, [], collect)
            { draft = draft, structure = structure };
        q.files.RemoveAll(f => string.Equals(f.Name, selected.Name, StringComparison.OrdinalIgnoreCase));
        if (selected.Header.Type == ScriptType.Check)
        {
            q.snapshot = collect();
            q.RunCheck(selected, ct, result);
        }
        else
        {
            // Ручной запуск игнорирует расписание, но сохраняет проверку папки шаблона.
            var manual = selected with { Header = selected.Header with { Enabled = true, Run = ScriptRun.Analyze } };
            q.RunTemplates(root, TemplateDefinition.Active(config, root, [manual]).ToList(), ct);
        }
        if (notes.Count > 0) result.Error = string.Join(Environment.NewLine, notes);
        else result.PreviewSummary = $"Находок: {q.findings.Count}";
        foreach (var hit in q.findings)
            result.PreviewFindings.Add($"{hit.File}:{hit.Line} · {hit.RuleId} · {hit.Message}");
    }

    internal static bool NeedsFacts(C4GenConfig config, string root) =>
        config.Rules.Enabled && RuleRunner.ListFiles(config.Rules,
            string.IsNullOrEmpty(config.BaseDirectory) ? root : config.BaseDirectory, root)
            .Any(s => s.Header.Enabled && s.Header.Run.HasFlag(ScriptRun.Analyze)
                && s.Header.Type is ScriptType.Template or ScriptType.Check);

    private static string Id(ScriptFile file) =>
        (file.Header.Type == ScriptType.Check ? "CHK." : "TPL.") + TemplateDefinition.Name(file);

    private QualityRule Add(ScriptFile file, TemplateRule? rule = null)
    {
        bool check = file.Header.Type == ScriptType.Check;
        string id = Id(file) + (rule == null ? "" : "." + rule.Id);
        string title = file.Header.Title.Length == 0 ? TemplateDefinition.Name(file) : file.Header.Title;
        if (id.IndexOfAny([':', '*', '?']) >= 0)
            throw new C4GenException($"Недопустимый идентификатор проверки {id}: {file.Name}");
        var item = new QualityRule(id, check ? "Проверки Lua" : "Шаблоны",
            rule == null ? title : title + " · " + rule.Id, Severity.Warning,
            rule?.Message ?? $"Проверка из {file.Name}.", $"Сверьте код с требованиями из {file.Name}.");
        if (!catalog.TryAdd(id, item)) throw new C4GenException($"Повторный идентификатор проверки {id}: {file.Name}");
        return item;
    }

    private IEnumerable<ScriptFile> Checks() => files.Where(f => f.Header.Type == ScriptType.Check
        && f.Header.Enabled && f.Header.Run.HasFlag(ScriptRun.Analyze));

    internal static IEnumerable<QualityRule> Catalog(C4GenConfig config, string root)
    {
        var q = new TemplateQuality(config, root, [], [], null);
        foreach (var script in TemplateDefinition.Active(config, root, q.files))
        {
            q.Add(script);
            try { q.Load(script, default); }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Повреждённый шаблон остаётся в каталоге. Подробности покажет анализ.
            }
        }
        foreach (var script in q.Checks()) q.Add(script);
        return q.catalog.Values;
    }

    internal TemplateDefinition Load(ScriptFile script, CancellationToken ct)
    {
        var def = TemplateDefinition.Load(script, limits, ct, files, snapshot, draft, structure);
        if (def.Rules.Any(r => r.Callback != null) && snapshot == null && collect != null)
        {
            snapshot = collect();
            def = TemplateDefinition.Load(script, limits, ct, files, snapshot, draft, structure);
        }
        foreach (var r in def.Rules) Add(script, r);
        return def;
    }

    internal static List<Finding> Run(C4GenConfig config, string root, string? only, List<string> notes,
        List<string> unavailable, out IReadOnlyList<QualityRule> templateRules, CancellationToken ct,
        Func<RuleSnapshot>? collect = null, bool analyze = false)
    {
        ct.ThrowIfCancellationRequested();
        var q = new TemplateQuality(config, root, notes, unavailable, collect);
        var scripts = TemplateDefinition.Active(config, root, q.files)
            .Where(s => only is null || TemplateDefinition.Name(s).Equals(only, StringComparison.OrdinalIgnoreCase)).ToList();
        if (only is not null && scripts.Count == 0)
            throw new C4GenException($"Активный шаблон «{only}» не найден. Список: c4gen analyze --rules.");
        if (analyze) q.snapshot = collect?.Invoke();
        q.RunTemplates(root, scripts, ct);
        if (analyze)
            foreach (var file in q.Checks()) q.RunCheck(file, ct);
        templateRules = q.catalog.Values.ToList();
        return q.findings;
    }

    private void RunTemplates(string root, List<ScriptFile> scripts, CancellationToken ct)
    {
        foreach (var script in scripts) Add(script);
        var issues = TemplateCheck.Run(root, scripts, limits, notes, ct, s => unavailable.Add(Id(s)), this);
        foreach (var issue in issues)
        {
            var mismatch = issue.Mismatch;
            findings.Add(FindingFor(catalog[Id(issue.Script)], issue.Path, mismatch.Line,
                $"Ожидалось «{Display(mismatch.Expected)}», получено «{Display(mismatch.Actual)}»."));
        }
    }

    private static Finding FindingFor(QualityRule rule, string path, int line, string message) => new()
    {
        Analyzer = RuleRunner.AnalyzerId, RuleId = rule.Id, Title = rule.Title, Category = rule.Category,
        Severity = rule.DefaultSeverity, Message = message, Subject = path, File = path, Line = line,
        Key = path, Fix = rule.Fix,
    };

    internal void Evaluate(ScriptFile script, TemplateDefinition def, TemplateMatch match,
        string path, string source, List<Token> tokens, CancellationToken ct)
    {
        foreach (var r in def.Rules)
        {
            ct.ThrowIfCancellationRequested();
            string id = Id(script) + "." + r.Id;
            try
            {
                if (r.Evaluate(def, match, path, source, tokens, ct) is { } hit)
                    findings.Add(FindingFor(catalog[id], path, hit.Line, hit.Message));
            }
            catch (FormatException e)
            {
                unavailable.Add(id);
                notes.Add($"{script.Name} ({id}, {path}): {e.Message}");
            }
        }
    }

    private void RunCheck(ScriptFile file, CancellationToken ct, RuleFileResult? preview = null)
    {
        ct.ThrowIfCancellationRequested();
        var rule = Add(file);
        var pending = new List<Finding>();
        try
        {
            var script = draft ?? new RuleFile(file.Name, File.ReadAllText(file.FullPath));
            var result = RuleHost.RunTemplate(script, limits, ct, lua =>
            {
                new QualityLua(files, limits).Register(lua);
                lua.Globals.Set("report", DynValue.NewCallback((_, a) =>
                {
                    if (a.Count != 2 || a[0].Type != DataType.Table || a[1].Type != DataType.String)
                        throw new ScriptRuntimeException("report: укажите факт или место и сообщение");
                    var at = a[0].Table;
                    string path = QualityLua.Required(at, at.Get("file").IsNil() ? "path" : "file").Replace('\\', '/');
                    var line = at.Get("line");
                    if (line.Type != DataType.Number || line.Number is < 1 or > int.MaxValue || line.Number != Math.Truncate(line.Number))
                        throw new ScriptRuntimeException("report: нужна строка файла (line)");
                    if (file.Header.Applies is not { } scope || TemplateFiles.Matches(scope, path))
                        pending.Add(FindingFor(rule, path, (int)line.Number, a[1].String) with { Key = path + "|" + a[1].String });
                    return DynValue.Nil;
                }));
            }, snapshot);
            preview?.Output.AddRange(result.Output);
            if (result.Error != null) throw new FormatException(result.Error);
            findings.AddRange(pending);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            unavailable.Add(rule.Id);
            notes.Add(e.Message.StartsWith(file.Name + ":", StringComparison.Ordinal)
                ? e.Message : $"{file.Name}: {e.Message}");
        }
    }

    private static string Display(string text)
    {
        var value = text.ReplaceLineEndings(" ");
        return value.Length > 120 ? value[..120] + "…" : value;
    }
}
