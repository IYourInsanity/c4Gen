using MoonSharp.Interpreter;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Templates;

public sealed class TemplateDefinition
{
    internal string FileName { get; }
    internal string Text { get; }
    internal LanguageProfile Language { get; }
    internal List<Token> Pattern { get; }
    internal RuleFile Script { get; }
    internal RuleLimits Limits { get; }
    internal RuleSnapshot Snapshot { get; }
    internal string? OutputPath { get; private set; }
    internal Dictionary<string, string> Parts { get; } = [];

    private TemplateDefinition(string name, string text, LanguageProfile language, RuleFile script,
        RuleLimits limits, RuleSnapshot snapshot, CancellationToken ct)
    {
        FileName = name;
        Text = text;
        Language = language;
        Pattern = new TemplateLexer(text, language, true, ct).Read();
        Script = script;
        Limits = limits;
        Snapshot = snapshot;
    }

    private void ReadOutput(Table spec)
    {
        if (!spec.Get("path").IsNil()) OutputPath = QualityLua.Required(spec, "path");
        var parts = spec.Get("parts");
        if (parts.IsNil()) return;
        if (parts.Type != DataType.Table) throw new ScriptRuntimeException("parts: нужна таблица");
        foreach (var pair in parts.Table.Pairs)
        {
            if (pair.Key.Type != DataType.String || pair.Value.Type != DataType.String ||
                !Pattern.Any(token => token.Gap == pair.Key.String))
                throw new ScriptRuntimeException("parts: укажите имя свободного места и строку");
            Parts.Add(pair.Key.String, pair.Value.String);
        }
    }

    internal List<TemplateRule> Rules { get; } = [];

    internal static string Name(RuleRunner.RuleFileInfo script) => Path.GetFileNameWithoutExtension(script.FullPath);

    internal static IEnumerable<RuleRunner.RuleFileInfo> Active(C4GenConfig config, string root,
        IReadOnlyList<RuleRunner.RuleFileInfo>? files = null)
    {
        if (!config.Rules.Enabled) return [];
        var baseDir = string.IsNullOrEmpty(config.BaseDirectory) ? root : config.BaseDirectory;
        var templates = (files ?? RuleRunner.ListFiles(config.Rules, baseDir, root))
            .Where(file => file.Header.Type == ScriptType.Template).ToList();
        foreach (var group in templates.GroupBy(Name, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(group.Key) || group.Key.IndexOfAny([':', '*', '?']) >= 0)
                throw new C4GenException($"Недопустимое имя шаблона: {group.First().Name}");
            if (group.Count() > 1)
                throw new C4GenException($"Имя шаблона «{group.Key}» должно быть уникальным: " +
                    string.Join(", ", group.Select(file => file.Name)));
        }
        var active = templates.Where(file => file.Header.Enabled && file.Header.Run.HasFlag(ScriptRun.Analyze)).ToList();
        if (active.Count == 0) return active;
        var roots = RuleRunner.WatchDirs(config.Rules, baseDir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in active)
        {
            // Даже простое имя соседа может вести за пределы правил через ссылку на папку.
            for (var dir = new FileInfo(file.FullPath).Directory; dir is not null; dir = dir.Parent)
            {
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new C4GenException($"{file.Name}: папка шаблона «{dir.Name}» — ссылка.");
                if (roots.Contains(dir.FullName)) break;
            }
        }
        return active;
    }

    internal TemplateMismatch? Check(string source, CancellationToken ct) =>
        TemplateMatcher.Match(Pattern, source, Language, ct).Mismatch;

    internal static TemplateDefinition Load(RuleRunner.RuleFileInfo scriptFile, RuleLimits limits, CancellationToken ct,
        IReadOnlyList<RuleRunner.RuleFileInfo>? files = null, RuleSnapshot? snapshot = null,
        RuleFile? draft = null, RuleFile? structure = null)
    {
        var script = draft ?? new RuleFile(scriptFile.Name, File.ReadAllText(scriptFile.FullPath));
        TemplateDefinition? loaded = null;
        snapshot ??= new RuleSnapshot();
        var context = new QualityLua(files ?? [], limits);
        bool declared = false;
        var result = RuleHost.RunTemplate(script, limits, ct, lua =>
        {
            context.Register(lua);
            lua.Globals.Set("file", DynValue.NewCallback((_, args) =>
            {
                if (args.Count != 1 || args[0].Type != DataType.String)
                    throw new ScriptRuntimeException("file: укажите имя соседнего файла");
                if (loaded is not null) throw new ScriptRuntimeException("file: шаблону нужен один файл структуры");
                string name = args[0].String;
                if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', ':', '\0']) >= 0 ||
                    Path.IsPathRooted(name))
                    throw new ScriptRuntimeException($"file: «{name}» — допустимо только имя соседнего файла");
                var language = context.Language(name)
                    ?? throw new ScriptRuntimeException($"file: неизвестный язык «{name}» (.cs.tpl, .ts.tpl, .tsx.tpl)");
                var path = Path.Combine(Path.GetDirectoryName(scriptFile.FullPath)!, name);
                if (structure is not null)
                {
                    if (!string.Equals(name, structure.Name, StringComparison.OrdinalIgnoreCase))
                        throw new ScriptRuntimeException("file: имя структуры изменилось. Проверьте черновик.");
                    if (System.Text.Encoding.UTF8.GetByteCount(structure.Code) > limits.MaxFileBytes)
                        throw new ScriptRuntimeException($"file: «{name}» превышает лимит размера");
                    loaded = new TemplateDefinition(name, structure.Code, language, script, limits, snapshot, ct);
                    return DynValue.NewString(loaded.Text);
                }
                var info = new FileInfo(path);
                if (!info.Exists) throw new ScriptRuntimeException($"file: «{name}» не найден");
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new ScriptRuntimeException($"file: «{name}» — ссылка");
                if (info.Length > limits.MaxFileBytes)
                    throw new ScriptRuntimeException($"file: «{name}» превышает лимит размера");
                string text = File.ReadAllText(path);
                loaded = new TemplateDefinition(name, text, language, script, limits, snapshot, ct);
                return DynValue.NewString(loaded.Text);
            }, "file"));

            lua.Globals.Set("template", DynValue.NewCallback((_, args) =>
            {
                if (declared) throw new ScriptRuntimeException("template: повторное объявление");
                if (args.Count != 1 || args[0].Type != DataType.Table || loaded is null ||
                    args[0].Table.Get("text").String != loaded.Text)
                    throw new ScriptRuntimeException("template: укажите text = file \"имя\"");
                loaded.ReadOutput(args[0].Table);
                loaded.Rules.AddRange(TemplateRule.Parse(args[0].Table.Get("rules"), loaded, ct));
                declared = true;
                return DynValue.Nil;
            }, "template"));
        }, snapshot);
        if (result.Error is not null) throw new FormatException(result.Error);
        if (!declared || loaded is null) throw new FormatException($"{script.Name}: отсутствует блок template");
        return loaded;
    }
}
