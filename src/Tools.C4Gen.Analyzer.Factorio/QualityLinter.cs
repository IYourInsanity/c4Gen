using System.Collections.Immutable;
using Loretta.CodeAnalysis;
using Loretta.CodeAnalysis.Lua;
using Loretta.CodeAnalysis.Lua.Syntax;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>
/// Правила кода мода, этап 4: качество Lua и производительность (FAC401–FAC406).
/// <list type="bullet">
/// <item>FAC401 — глобальные переменные и функции без local (общая среда мода: случайные совпадения имён между файлами);</item>
/// <item>FAC402 — чтение глобальной, которую мод нигде не задаёт и которой нет в Lua и Factorio, — скорее всего опечатка;</item>
/// <item>FAC403 — неиспользуемые локальные переменные и функции;</item>
/// <item>FAC404 — локальная перекрывает внешнюю с тем же именем;</item>
/// <item>FAC405 — тяжёлые поиски (find_entities_filtered…) в on_tick без прореживания по тикам;</item>
/// <item>FAC406 — перебор сохранённых в storage сущностей без проверки .valid.</item>
/// </list>
/// Работает по областям видимости Loretta: все файлы мода — один Script (у мода одна среда Lua на стадию).
/// </summary>
public static class QualityLinter
{
    private const string Performance = "https://wiki.factorio.com/Tutorial:Modding_tutorial/Gangsir#Performance";
    private const string Valid = "https://lua-api.factorio.com/latest/auxiliary/storage.html";
    private const string Libraries = "https://lua-api.factorio.com/latest/auxiliary/libraries.html";
    private const string LuaManual = "https://www.lua.org/manual/5.2/manual.html#3.5";

    private static readonly LuaParseOptions Options = new(LuaSyntaxOptions.Lua52);

    /// <summary>Глобалы Lua 5.2 в Factorio и окружения отладчиков/профайлеров.</summary>
    private static readonly HashSet<string> KnownGlobals = new(StringComparer.Ordinal)
    {
        "_G", "_VERSION", "assert", "error", "getmetatable", "setmetatable", "ipairs", "pairs", "next", "pcall", "xpcall", "print",
        "rawequal", "rawget", "rawlen", "rawset", "select", "tonumber", "tostring", "type", "load", "unpack", "collectgarbage",
        "bit32", "debug", "coroutine", "table_size", "defines", "feature_flags", "circuit_connector_definitions", "universal_connector_template",
        "__DebugAdapter", "__Profiler", "lldebugger", "__core__", "__base__", "space_age", "quality", "elevated_rails",
    };

    /// <summary>Поиски по поверхности: дорогие, если их делать каждый тик.</summary>
    private static readonly HashSet<string> HeavyCalls = new(StringComparer.Ordinal)
    {
        "find_entities", "find_entities_filtered", "count_entities_filtered", "find_tiles_filtered", "count_tiles_filtered",
        "find_units", "find_nearest_enemy", "find_nearest_enemy_entity_with_owner", "find_non_colliding_position",
        "find_non_colliding_position_in_box", "find_enemy_units", "find_decoratives_filtered", "find_logistic_network_by_position",
    };

    /// <summary>Члены LuaEntity: обращение к ним у недействительной сущности — ошибка.</summary>
    private static readonly HashSet<string> EntityMembers = new(StringComparer.Ordinal)
    {
        "position", "surface", "unit_number", "energy", "direction", "force", "health", "active", "operable", "minable", "orientation",
        "speed", "last_user", "burner", "fluidbox", "temperature", "name", "type", "status", "bounding_box", "drop_position",
        "get_inventory", "get_output_inventory", "get_module_inventory", "get_fuel_inventory", "insert", "remove_item", "get_item_count",
        "destroy", "die", "teleport", "set_recipe", "get_recipe", "get_control_behavior", "get_or_create_control_behavior",
        "set_driver", "get_driver", "rotate", "order_deconstruction", "clear_items_inside", "get_circuit_network", "get_signal",
        "set_filter", "get_filter", "connect_neighbour", "disconnect_neighbour", "get_wire_connector", "update_connections",
    };

    public static List<LintFinding> Check(Mod mod)
    {
        var findings = new List<LintFinding>();
        var trees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        foreach (var (file, text) in mod.LuaFiles)
        {
            try
            {
                trees[file] = LuaSyntaxTree.ParseText(text, Options, file);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // нечитаемый файл — разбор пропускаем, об этом говорят правила FAC00x
            }
        }
        if (trees.Count == 0) return findings;

        var script = new Script(trees.Values.ToImmutableArray());
        var control = ModLinter.ControlFiles(mod, f => trees.GetValueOrDefault(f));
        var fileOf = trees.ToDictionary(t => t.Value, t => t.Key);

        string FileOf(SyntaxNode node) => fileOf.GetValueOrDefault(node.SyntaxTree, "?");
        int LineOf(SyntaxNode node) => node.SyntaxTree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
        void Add(string rule, string severity, string message, SyntaxNode at, string key, string help) =>
            findings.Add(new LintFinding(rule, severity, message, mod.Evidence(FileOf(at)), LineOf(at), $"{mod.Name}|{FileOf(at)}|{key}", help));

        // ---- все переменные мода (по объявлениям и обращениям)
        var variables = new HashSet<IVariable>(ReferenceEqualityComparer.Instance);
        foreach (var tree in trees.Values)
            foreach (var node in tree.GetRoot().DescendantNodes())
                if (node is IdentifierNameSyntax or LocalDeclarationNameSyntax or NamedParameterSyntax && script.GetVariable(node) is { } variable)
                    variables.Add(variable);

        var globals = variables.Where(v => v.Kind == VariableKind.Global).ToList();
        var assigned = globals.Where(v => v.WriteLocations.Any()).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);

        // ---- FAC401: глобальные без local (в control-обработчиках это уже FAC101 — не дублируем)
        foreach (var byFile in globals
                     .Where(v => !ModLinter.EngineGlobals.Contains(v.Name) && !KnownGlobals.Contains(v.Name) && v.WriteLocations.Any())
                     .Where(v => !v.WriteLocations.Any(w => control.Contains(FileOf(w)) && ModLinter.EnclosingFunction(w) is not null))
                     .Select(v => (Variable: v, First: v.WriteLocations.MinBy(w => (FileOf(w), w.Span.Start))!))
                     .GroupBy(x => FileOf(x.First)))
        {
            var list = byFile.OrderBy(x => x.First.Span.Start).ToList();
            Add("FAC401", "Info",
                $"Глобальные без local: {Names(list.Select(x => x.Variable.Name))}. Все файлы мода делят одну среду — легко случайно перезаписать имя из другого файла; local ещё и быстрее.",
                list[0].First, "globals", LuaManual);
        }

        // ---- FAC402: чтение неизвестной глобальной
        foreach (var variable in globals.Where(v => !v.WriteLocations.Any() && !assigned.Contains(v.Name)
                                                    && !ModLinter.EngineGlobals.Contains(v.Name) && !KnownGlobals.Contains(v.Name)))
        {
            if (variable.ReadLocations.MinBy(r => (FileOf(r), r.Span.Start)) is not { } first) continue;
            Add("FAC402", "Warning",
                $"«{variable.Name}» читается как глобальная, но мод её нигде не задаёт, а в Lua и Factorio такой нет: вероятно, опечатка или забытый require — будет nil.",
                first, "unknown-" + variable.Name, Libraries);
        }

        // ---- FAC403: неиспользуемые локальные; FAC404: перекрытие имён
        var unused = new List<IVariable>();
        var shadows = new List<(IVariable Inner, IVariable Outer)>();
        foreach (var variable in variables)
        {
            if (variable.Declaration is not { } declaration || variable.Name.StartsWith('_')) continue;
            if (variable.Kind == VariableKind.Local && !variable.ReadLocations.Any()) unused.Add(variable);
            if (variable.Kind is VariableKind.Local or VariableKind.Parameter or VariableKind.Iteration && Outer(variable, declaration) is { } outer)
                shadows.Add((variable, outer));
        }
        foreach (var byFile in unused.GroupBy(v => FileOf(v.Declaration!)))
        {
            var list = byFile.OrderBy(v => v.Declaration!.Span.Start).ToList();
            Add("FAC403", "Info", $"Неиспользуемые локальные: {Names(list.Select(v => v.Name))}. Удалите или назовите с «_», если так задумано.",
                list[0].Declaration!, "unused", LuaManual);
        }
        foreach (var byFile in shadows.GroupBy(s => FileOf(s.Inner.Declaration!)))
        {
            var list = byFile.OrderBy(s => s.Inner.Declaration!.Span.Start).ToList();
            Add("FAC404", "Info",
                $"Локальные перекрывают внешние с тем же именем: {Names(list.Select(s => $"{s.Inner.Name} (строка {LineOf(s.Inner.Declaration!)}, внешняя — {LineOf(s.Outer.Declaration!)})"))}. Легко изменить не ту переменную.",
                list[0].Inner.Declaration!, "shadow", LuaManual);
        }

        // ---- FAC405, FAC406 — только control-стадия
        foreach (var file in control)
        {
            if (!trees.TryGetValue(file, out var tree)) continue;
            var root = tree.GetRoot();

            foreach (var call in root.DescendantNodes().OfType<FunctionCallExpressionSyntax>())
            {
                if (LuaScanner.PathOf(call.Expression, Empty) is not ["script", "on_event"]) continue;
                if (LuaScanner.Arguments(call.Argument) is not [var events, var handler, ..]) continue;
                if (!events.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Any(m => m.MemberName.Text == "on_tick")) continue;
                if (ModLinter.FunctionOf(script, handler) is not { } body) continue;
                // API Factorio вызывается через точку (surface.find_entities_filtered{…}), но встречается и через двоеточие
                var heavy = body.DescendantNodes()
                    .Select(n => n switch
                    {
                        FunctionCallExpressionSyntax { Expression: MemberAccessExpressionSyntax m } when HeavyCalls.Contains(m.MemberName.Text) => (Node: (SyntaxNode)n, Name: m.MemberName.Text),
                        MethodCallExpressionSyntax m when HeavyCalls.Contains(m.Identifier.Text) => (Node: n, Name: m.Identifier.Text),
                        _ => (Node: (SyntaxNode?)null, Name: ""),
                    })
                    .Where(x => x.Node is not null)
                    .ToList();
                if (heavy.Count == 0 || Throttled(body)) continue;
                Add("FAC405", "Warning",
                    $"on_tick вызывает {Names(heavy.Select(h => h.Name).Distinct())} каждый тик (60 раз в секунду) — это заметно в UPS. " +
                    "Используйте script.on_nth_tick, обрабатывайте часть объектов за тик или кэшируйте найденное в storage и обновляйте по событиям постройки/разрушения.",
                    heavy[0].Node!, "on-tick-" + LineOf(call), Performance);
            }

            foreach (var loop in root.DescendantNodes().OfType<GenericForStatementSyntax>())
            {
                if (loop.Expressions.FirstOrDefault() is not FunctionCallExpressionSyntax iterator
                    || LuaScanner.Arguments(iterator.Argument) is not [var source, ..]
                    || LuaScanner.PathOf(source, Empty) is not [var head, _, ..] || head is not ("storage" or "global")) continue;
                if (loop.Identifiers.Count < 2) continue;
                var value = loop.Identifiers[1].ToString().Trim();
                var body = loop.Body;
                if (body.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(m => m.MemberName.Text == "valid")) continue;
                var uses = body.DescendantNodes().Where(n => EntityUse(n, value)).ToList();
                if (uses.Count == 0) continue;
                Add("FAC406", "Warning",
                    $"Перебор {string.Join('.', LuaScanner.PathOf(source, Empty)!)} использует «{value}» как сущность без проверки .valid: сохранённую сущность могли разобрать или уничтожить — обращение упадёт с ошибкой. " +
                    $"Добавьте if {value}.valid then … (или удаляйте запись по on_object_destroyed).",
                    uses[0], "valid-" + LineOf(loop), Valid);
            }
        }
        return findings;
    }

    private static readonly LuaScanner.Constants Empty = new();

    /// <summary>Внешняя переменная с тем же именем, объявленная раньше (в объемлющих областях, не глобальная).</summary>
    private static IVariable? Outer(IVariable variable, SyntaxNode declaration)
    {
        for (var scope = variable.ContainingScope?.ContainingScope; scope is not null && scope.Kind != ScopeKind.Global; scope = scope.ContainingScope)
            foreach (var other in scope.DeclaredVariables)
                if (other.Name == variable.Name && other.Kind != VariableKind.Global && other.Declaration is { } at
                    && at.SyntaxTree == declaration.SyntaxTree && at.Span.Start < declaration.Span.Start)
                    return other;
        return null;
    }

    /// <summary>В обработчике есть прореживание: event.tick % N, game.tick % N.</summary>
    private static bool Throttled(SyntaxNode body) =>
        body.DescendantNodes().OfType<BinaryExpressionSyntax>().Any(b => b.OperatorToken.Text == "%");

    /// <summary>value.position, value:destroy(), value.entity.position, value.entity:destroy().</summary>
    private static bool EntityUse(SyntaxNode node, string value) => node switch
    {
        MemberAccessExpressionSyntax member => EntityMembers.Contains(member.MemberName.Text) && IsValueOrEntity(member.Expression, value),
        MethodCallExpressionSyntax method => EntityMembers.Contains(method.Identifier.Text) && IsValueOrEntity(method.Expression, value),
        _ => false,
    };

    private static bool IsValueOrEntity(ExpressionSyntax expression, string value) => expression switch
    {
        IdentifierNameSyntax id => id.Name == value,
        MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax id, MemberName.Text: "entity" } => id.Name == value,
        _ => false,
    };

    private static string Names(IEnumerable<string> names)
    {
        var list = names.ToList();
        return string.Join(", ", list.Take(8)) + (list.Count > 8 ? $" и ещё {list.Count - 8}" : "");
    }
}
