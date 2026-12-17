using Loretta.CodeAnalysis;
using Loretta.CodeAnalysis.Lua;
using Loretta.CodeAnalysis.Lua.Syntax;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>
/// Правила кода мода, этап 3: стадия данных (settings/data) — FAC301–FAC306. Смотрит на всю сборку сразу:
/// чьи прототипы правятся, где совпадают имена.
/// <list type="bullet">
/// <item>FAC301 — чужие прототипы правятся в data.lua, а не в data-updates/data-final-fixes;</item>
/// <item>FAC302 — прототип или целый тип заменяется таблицей целиком: правки других модов теряются;</item>
/// <item>FAC303 — копия прототипа без table.deepcopy: меняется оригинал;</item>
/// <item>FAC304 — одно имя прототипа (того же типа) объявляют два мода;</item>
/// <item>FAC305 — имя настройки мода без префикса мода (настройки всех модов — в одном пространстве имён);</item>
/// <item>FAC306 — у новых предметов, жидкостей, технологий и настроек нет перевода названия (locale) и localised_name.</item>
/// </list>
/// </summary>
public static class DataLinter
{
    private const string Lifecycle = "https://lua-api.factorio.com/latest/auxiliary/data-lifecycle.html";
    private const string Tutorial = "https://wiki.factorio.com/Tutorial:Modding_tutorial/Gangsir";
    private const string Localisation = "https://wiki.factorio.com/Tutorial:Localisation";
    private const string Settings = "https://wiki.factorio.com/Tutorial:Mod_settings";

    private static readonly LuaParseOptions Options = new(LuaSyntaxOptions.Lua52);
    private static readonly string[] DataStages = ["data.lua", "data-updates.lua", "data-final-fixes.lua"];
    private static readonly string[] SettingsStages = ["settings.lua", "settings-updates.lua", "settings-final-fixes.lua"];

    private static readonly HashSet<string> SettingTypes = new(StringComparer.Ordinal)
    {
        "bool-setting", "int-setting", "double-setting", "string-setting", "color-setting",
    };

    /// <summary>Тип прототипа → секция locale для названия.</summary>
    private static string? LocaleSection(string type) => type switch
    {
        "item" or "ammo" or "capsule" or "gun" or "armor" or "module" or "tool" or "repair-tool" or "item-with-entity-data"
            or "rail-planner" or "selection-tool" or "blueprint" or "deconstruction-item" or "upgrade-item" or "space-platform-starter-pack" => "item-name",
        "fluid" => "fluid-name",
        "technology" => "technology-name",
        _ when SettingTypes.Contains(type) => "mod-setting-name",
        _ => null,
    };

    private sealed record Definition(Mod Mod, string File, int Line, string Type, string Name, bool HasLocalisedName);

    public static Dictionary<Mod, List<LintFinding>> CheckAll(IReadOnlyList<Mod> mods)
    {
        var result = mods.ToDictionary(m => m, _ => new List<LintFinding>());
        var definitions = new List<Definition>();
        var parsed = new Dictionary<(Mod, string), SyntaxTree>();

        SyntaxTree? Tree(Mod mod, string file)
        {
            if (parsed.TryGetValue((mod, file), out var cached)) return cached;
            if (!mod.LuaFiles.TryGetValue(file, out var text)) return null;
            try
            {
                return parsed[(mod, file)] = LuaSyntaxTree.ParseText(text, Options, file);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        // ---- файлы стадий и объявления прототипов всех модов
        var stageOf = new Dictionary<Mod, Dictionary<string, string>>();
        foreach (var mod in mods)
        {
            var stages = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in SettingsStages.Concat(DataStages))
                foreach (var file in ModLinter.StageFiles(mod, entry, f => Tree(mod, f)))
                    stages.TryAdd(file, entry);
            stageOf[mod] = stages;

            foreach (var (file, _) in stages)
            {
                if (Tree(mod, file) is not { } tree) continue;
                var constants = new LuaScanner.Constants();
                var root = tree.GetRoot();
                constants.Visit(root);
                foreach (var prototype in Prototypes(root))
                {
                    if (LuaScanner.StringOf(LuaScanner.Field(prototype, "type"), constants) is not { } type
                        || LuaScanner.StringOf(LuaScanner.Field(prototype, "name"), constants) is not { } name) continue;
                    definitions.Add(new Definition(mod, file, Line(tree, prototype), type, name, LuaScanner.Field(prototype, "localised_name") is not null));
                }
            }
        }
        var owners = definitions.GroupBy(d => $"{d.Type}/{d.Name}").ToDictionary(g => g.Key, g => g.First().Mod, StringComparer.Ordinal);

        // ---- FAC304: одно имя у двух модов
        foreach (var group in definitions.GroupBy(d => $"{d.Type}/{d.Name}").Where(g => g.Select(d => d.Mod).Distinct().Count() > 1))
        {
            var first = group.First();
            foreach (var other in group.Where(d => d.Mod != first.Mod).GroupBy(d => d.Mod).Select(g => g.First()))
                result[other.Mod].Add(new LintFinding("FAC304", "Warning",
                    $"{group.Key}: это имя уже объявил {first.Mod.Name} — один из прототипов перезапишет другой. Добавьте префикс мода к имени.",
                    other.Mod.Evidence(other.File), other.Line, $"{other.Mod.Name}|collision|{group.Key}", Tutorial));
        }

        foreach (var mod in mods)
        {
            var findings = result[mod];
            var reported = new HashSet<string>(StringComparer.Ordinal);
            void Add(string rule, string severity, string message, string file, int line, string key, string help)
            {
                if (reported.Add(rule + "|" + key))
                    findings.Add(new LintFinding(rule, severity, message, mod.Evidence(file), line, $"{mod.Name}|{key}", help));
            }

            foreach (var (file, stage) in stageOf[mod])
            {
                if (Tree(mod, file) is not { } tree) continue;
                var root = tree.GetRoot();
                var constants = new LuaScanner.Constants();
                constants.Visit(root);
                string? Owner(string type, string name) => owners.TryGetValue($"{type}/{name}", out var owner) ? owner.Name : null;

                // ---- FAC301, FAC302: записи в data.raw
                foreach (var assignment in root.DescendantNodes().OfType<AssignmentStatementSyntax>())
                {
                    for (var i = 0; i < assignment.Variables.Count; i++)
                    {
                        if (LuaScanner.PathOf(assignment.Variables[i], constants) is not ["data", "raw", var type, ..] path || type == "?") continue;
                        var values = assignment.EqualsValues.Values;
                        if (i < values.Count && values[i] is LiteralExpressionSyntax { Token.Text: "nil" }) continue; // удаление — не замена
                        var line = Line(tree, assignment);
                        if (path.Count == 3)
                        {
                            Add("FAC302", "Error", $"data.raw[\"{type}\"] заменяется целиком: исчезнут прототипы игры и всех модов этого типа.",
                                file, line, $"replace-type-{type}", Lifecycle);
                            continue;
                        }
                        var name = path[3];
                        if (name == "?") continue;
                        var owner = Owner(type, name);
                        var foreign = owner is null || owner != mod.Name;
                        if (path.Count == 4 && foreign)
                            Add("FAC302", "Warning",
                                $"data.raw[\"{type}\"][\"{name}\"] заменяется целиком ({owner ?? "игра"}): правки других модов, сделанные раньше, теряются. Меняйте отдельные поля.",
                                file, line, $"replace-{type}/{name}", Lifecycle);
                        else if (stage == "data.lua" && owner is not null && owner != mod.Name)
                            Add("FAC301", "Warning",
                                $"Прототип {type}/{name} мода {owner} правится в data.lua: изменения других модов в data-updates его перезапишут или не увидят. Правьте чужое в data-updates.lua или data-final-fixes.lua.",
                                file, line, $"stage-{type}/{name}", Lifecycle);
                    }
                }

                // ---- FAC303: копия прототипа без deepcopy
                foreach (var local in root.DescendantNodes().OfType<LocalVariableDeclarationStatementSyntax>())
                {
                    if (local.EqualsValues is not { } values) continue;
                    for (var i = 0; i < local.Names.Count && i < values.Values.Count; i++)
                    {
                        if (LuaScanner.PathOf(values.Values[i], constants) is not ["data", "raw", _, _]) continue;
                        var variable = local.Names[i].Name;
                        var scope = local.Parent ?? root;
                        var renamed = scope.DescendantNodes().OfType<AssignmentStatementSyntax>()
                            .Any(a => a.Variables.Any(v => LuaScanner.PathOf(v, constants) is [var head, "name"] && head == variable));
                        var extended = scope.DescendantNodes().OfType<MethodCallExpressionSyntax>()
                            .Where(m => m.Expression is IdentifierNameSyntax { Name: "data" } && m.Identifier.Text == "extend")
                            .Any(m => m.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => id.Name == variable));
                        if (renamed && extended)
                            Add("FAC303", "Error",
                                $"«{variable}» — это сам прототип из data.raw, а не копия: смена name и data:extend испортят оригинал. Нужно table.deepcopy(…).",
                                file, Line(tree, local), $"copy-{variable}", Tutorial);
                    }
                }
            }

            // ---- FAC305: имена настроек без префикса мода
            foreach (var setting in definitions.Where(d => d.Mod == mod && SettingTypes.Contains(d.Type)))
                if (!HasModPrefix(mod.Name, setting.Name))
                    Add("FAC305", "Info",
                        $"Настройка «{setting.Name}» без префикса мода: имена настроек общие для всех модов — легко столкнуться. Например, {Initials(mod.Name)}-{setting.Name}.",
                        setting.File, setting.Line, $"setting-{setting.Name}", Settings);

            // ---- FAC306: нет перевода названия
            var locale = Locale(mod);
            var missing = definitions
                .Where(d => d.Mod == mod && !d.HasLocalisedName && LocaleSection(d.Type) is { } section && !locale.Contains($"{section}.{d.Name}"))
                .ToList();
            if (missing.Count > 0)
            {
                var first = missing[0];
                var names = string.Join(", ", missing.Take(6).Select(d => $"{LocaleSection(d.Type)}.{d.Name}"));
                Add("FAC306", "Info",
                    $"Нет перевода названия у {missing.Count} прототипов ({names}{(missing.Count > 6 ? ", …" : "")}): в игре будет «Unknown key». Добавьте locale/en/*.cfg.",
                    first.File, first.Line, "locale", Localisation);
            }
        }
        return result;
    }

    /// <summary>Таблицы прототипов в data:extend({ {…}, {…} }).</summary>
    internal static IEnumerable<TableConstructorExpressionSyntax> Prototypes(SyntaxNode root)
    {
        foreach (var method in root.DescendantNodes().OfType<MethodCallExpressionSyntax>())
        {
            if (method.Expression is not IdentifierNameSyntax { Name: "data" } || method.Identifier.Text != "extend") continue;
            if (LuaScanner.Arguments(method.Argument) is not [TableConstructorExpressionSyntax list, ..]) continue;
            foreach (var field in list.Fields)
                if (field is UnkeyedTableFieldSyntax { Value: TableConstructorExpressionSyntax prototype }) yield return prototype;
        }
    }

    /// <summary>Ключи переводов мода: «item-name.logistic-crate» (все языки).</summary>
    private static HashSet<string> Locale(Mod mod)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in mod.LocaleFiles.Values)
        {
            var section = "";
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is ';' or '#') continue;
                if (line[0] == '[' && line.EndsWith(']')) section = line[1..^1].Trim();
                else if (line.IndexOf('=') is > 0 and var eq) keys.Add($"{section}.{line[..eq].Trim()}");
            }
        }
        return keys;
    }

    private static int Line(SyntaxTree tree, SyntaxNode node) => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;

    /// <summary>«logistics-core» → «lc».</summary>
    internal static string Initials(string modName) =>
        string.Concat(modName.Split(new[] { '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToLowerInvariant(p[0])));

    /// <summary>Начинается с имени мода, его первой части или инициалов (с разделителем).</summary>
    internal static bool HasModPrefix(string modName, string name)
    {
        var lower = name.ToLowerInvariant();
        var mod = modName.ToLowerInvariant();
        var first = mod.Split(new[] { '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? mod;
        var initials = Initials(modName);
        return lower.StartsWith(mod, StringComparison.Ordinal)
               || lower.StartsWith(first + "-", StringComparison.Ordinal) || lower.StartsWith(first + "_", StringComparison.Ordinal)
               || (initials.Length >= 2 && (lower.StartsWith(initials + "-", StringComparison.Ordinal) || lower.StartsWith(initials + "_", StringComparison.Ordinal)));
    }
}
