using System.Collections.Immutable;
using Loretta.CodeAnalysis;
using Loretta.CodeAnalysis.Lua;
using Loretta.CodeAnalysis.Lua.Syntax;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>
/// Правила кода мода, этап 2: сверка с официальным API игры (<see cref="FactorioApi"/>) — FAC201–FAC213.
/// <list type="bullet">
/// <item>FAC201 — defines.* такого нет (опечатка, удалено или переименовано);</item>
/// <item>FAC202 — у глобального объекта (game, script, rendering…) нет такого метода или атрибута;</item>
/// <item>FAC203 — в данных события нет такого поля (event.entiy вместо event.entity);</item>
/// <item>FAC211 — неизвестный тип прототипа в data:extend и data.raw;</item>
/// <item>FAC212 — у прототипа нет такого свойства (опечатка — игра молча проигнорирует);</item>
/// <item>FAC213 — устаревший тип прототипа.</item>
/// </list>
/// </summary>
public static class ApiLinter
{
    private const string Runtime = "https://lua-api.factorio.com/latest/";
    private const string Prototype = "https://lua-api.factorio.com/latest/prototypes.html";
    private static readonly LuaParseOptions Options = new(LuaSyntaxOptions.Lua52);
    private static readonly LuaScanner.Constants NoConstants = new();

    public static List<LintFinding> Check(Mod mod, FactorioApi api)
    {
        var findings = new List<LintFinding>();
        var trees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        SyntaxTree? Tree(string file)
        {
            if (trees.TryGetValue(file, out var cached)) return cached;
            if (!mod.LuaFiles.TryGetValue(file, out var text)) return null;
            try
            {
                return trees[file] = LuaSyntaxTree.ParseText(text, Options, file);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }
        var control = ModLinter.ControlFiles(mod, Tree);

        foreach (var file in mod.LuaFiles.Keys)
        {
            if (Tree(file) is not { } tree) continue;
            var root = tree.GetRoot();
            var script = new Script(ImmutableArray.Create(tree));
            var constants = new LuaScanner.Constants();
            constants.Visit(root);
            var reported = new HashSet<string>(StringComparer.Ordinal);
            int LineOf(SyntaxNode node) => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
            void Add(string rule, string severity, string message, SyntaxNode node, string key, string help)
            {
                if (reported.Add(rule + "|" + key))
                    findings.Add(new LintFinding(rule, severity, message, mod.Evidence(file), LineOf(node), $"{mod.Name}|{file}|{key}", help));
            }
            bool IsGlobal(IdentifierNameSyntax id) => script.GetVariable(id) is { Kind: VariableKind.Global };

            // ---- FAC201: defines (самая длинная цепочка, проверяем первый несуществующий шаг)
            if (api.Defines.Count > 1)
                foreach (var member in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                {
                    if (member.Parent is MemberAccessExpressionSyntax outer && outer.Expression == member) continue;
                    if (LuaScanner.PathOf(member, NoConstants) is not ["defines", ..] path || RootId(member) is not { } id || !IsGlobal(id)) continue;
                    for (var i = 2; i <= path.Count; i++)
                    {
                        var prefix = string.Join('.', path.Take(i));
                        if (api.Defines.Contains(prefix)) continue;
                        if (path[i - 1] == "?") break;
                        Add("FAC201", "Error", $"{prefix}: в API Factorio {api.Version} такого нет — опечатка, удалено или переименовано.", member, prefix, Runtime + "defines.html");
                        break;
                    }
                }

            // ---- FAC202: члены глобальных объектов
            if (api.HasRuntime)
                foreach (var member in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                {
                    if (member.Expression is not IdentifierNameSyntax obj || !api.GlobalObjects.TryGetValue(obj.Name, out var className) || !IsGlobal(obj)) continue;
                    var name = member.MemberName.Text;
                    if (!api.HasMember(className, name))
                        Add("FAC202", "Error", $"{obj.Name}.{name}: у {className} в API {api.Version} нет такого метода или атрибута.", member, $"{obj.Name}.{name}", $"{Runtime}classes/{className}.html");
                }
            foreach (var method in root.DescendantNodes().OfType<MethodCallExpressionSyntax>())
            {
                if (!api.HasRuntime || method.Expression is not IdentifierNameSyntax obj || !api.GlobalObjects.TryGetValue(obj.Name, out var className) || !IsGlobal(obj)) continue;
                var name = method.Identifier.Text;
                if (!api.HasMember(className, name))
                    Add("FAC202", "Error", $"{obj.Name}:{name}: у {className} в API {api.Version} нет такого метода.", method, $"{obj.Name}.{name}", $"{Runtime}classes/{className}.html");
            }

            // ---- FAC203: поля данных события у параметра обработчика
            if (api.HasRuntime && control.Contains(file))
                foreach (var call in root.DescendantNodes().OfType<FunctionCallExpressionSyntax>())
                {
                    if (LuaScanner.PathOf(call.Expression, NoConstants) is not ["script", "on_event"]) continue;
                    if (LuaScanner.Arguments(call.Argument) is not [var events, AnonymousFunctionExpressionSyntax handler, ..]) continue;
                    var names = EventNames(events);
                    if (names.Count == 0 || names.Any(n => !api.Events.ContainsKey(n))) continue; // свои события / неизвестные — не проверяем
                    var fields = names.SelectMany(n => api.Events[n]).ToHashSet(StringComparer.Ordinal);
                    if (handler.Parameters.Parameters.FirstOrDefault() is not NamedParameterSyntax { Name: var parameterName }) continue;
                    // параметр именно этого обработчика (а не одноимённая переменная вложенной функции)
                    bool IsParameter(IdentifierNameSyntax id) =>
                        id.Name == parameterName
                        && script.GetVariable(id) is { Kind: VariableKind.Parameter, Declaration: { } declaration }
                        && declaration.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().FirstOrDefault() == handler;
                    foreach (var access in handler.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        if (access.Expression is not IdentifierNameSyntax target || !IsParameter(target)) continue;
                        var field = access.MemberName.Text;
                        if (!fields.Contains(field))
                            Add("FAC203", "Error",
                                $"{parameterName}.{field}: в данных события {string.Join(" / ", names)} такого поля нет (есть: {string.Join(", ", fields.Order().Take(12))}{(fields.Count > 12 ? ", …" : "")}).",
                                access, $"{names[0]}.{field}", $"{Runtime}events.html#{names[0]}");
                    }
                }

            if (!api.HasPrototypes || control.Contains(file)) continue;

            // ---- FAC211–FAC213: прототипы в data:extend
            foreach (var method in root.DescendantNodes().OfType<MethodCallExpressionSyntax>())
            {
                if (method.Expression is not IdentifierNameSyntax { Name: "data" } || method.Identifier.Text != "extend") continue;
                if (LuaScanner.Arguments(method.Argument) is not [TableConstructorExpressionSyntax list, ..]) continue;
                foreach (var field in list.Fields)
                {
                    if (field is not UnkeyedTableFieldSyntax { Value: TableConstructorExpressionSyntax prototype }) continue;
                    if (LuaScanner.StringOf(LuaScanner.Field(prototype, "type"), constants) is not { } type) continue;
                    if (!api.PrototypeTypes.TryGetValue(type, out var prototypeName))
                    {
                        Add("FAC211", "Error", $"type = \"{type}\": такого типа прототипа в API {api.Version} нет.", prototype, "type-" + type, Prototype);
                        continue;
                    }
                    if (api.Prototypes[prototypeName].Deprecated)
                        Add("FAC213", "Warning", $"{type} ({prototypeName}) помечен устаревшим в API {api.Version}.", prototype, "deprecated-" + type, $"{Runtime}prototypes/{prototypeName}.html");
                    foreach (var keyed in prototype.Fields.OfType<IdentifierKeyedTableFieldSyntax>())
                    {
                        var key = keyed.Identifier.Text;
                        if (!api.HasProperty(prototypeName, key))
                            Add("FAC212", "Warning", $"{type}.{key}: у {prototypeName} нет такого свойства — игра его проигнорирует (опечатка?).", keyed, $"{type}.{key}", $"{Runtime}prototypes/{prototypeName}.html");
                    }
                }
            }
            foreach (var element in root.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
            {
                if (LuaScanner.PathOf(element, constants) is not ["data", "raw", var type] || type == "?") continue;
                if (!api.PrototypeTypes.ContainsKey(type))
                    Add("FAC211", "Error", $"data.raw[\"{type}\"]: такого типа прототипа в API {api.Version} нет.", element, "raw-" + type, Prototype);
            }
        }
        return findings;
    }

    private static IdentifierNameSyntax? RootId(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax id => id,
        MemberAccessExpressionSyntax m => RootId(m.Expression),
        ElementAccessExpressionSyntax el => RootId(el.Expression),
        _ => null,
    };

    /// <summary>defines.events.x или { defines.events.x, … } → имена событий; иное (свои события, переменные) — пусто.</summary>
    private static List<string> EventNames(ExpressionSyntax argument)
    {
        var values = argument is TableConstructorExpressionSyntax table
            ? table.Fields.OfType<UnkeyedTableFieldSyntax>().Select(f => f.Value).ToList()
            : [argument];
        var names = new List<string>();
        foreach (var value in values)
        {
            if (LuaScanner.PathOf(value, NoConstants) is ["defines", "events", var name]) names.Add(name);
            else return [];
        }
        return names;
    }
}
