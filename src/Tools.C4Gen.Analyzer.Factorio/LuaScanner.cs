using Loretta.CodeAnalysis;
using Loretta.CodeAnalysis.Lua;
using Loretta.CodeAnalysis.Lua.Syntax;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>
/// Разбор Lua по синтаксическому дереву (Loretta, Lua 5.2 — как в Factorio), без исполнения.
/// В отличие от регулярных выражений видит:
/// <list type="bullet">
/// <item>строки из констант файла: <c>local IFACE = "logistics"</c>, <c>local names = { api = "x" }</c>, склейку <c>"a" .. "b"</c>;</item>
/// <item>таблицу интерфейса, объявленную заранее: <c>local api = { … }; remote.add_interface("x", api)</c>;</item>
/// <item>вызовы в любом месте (внутри функций, условий), комментарии и строки не путаются с кодом.</item>
/// </list>
/// Если разбор упал — <see cref="LuaRegexScanner"/>.
/// </summary>
public static class LuaScanner
{
    private static readonly LuaParseOptions Options = new(LuaSyntaxOptions.Lua52);

    public static LuaFacts Scan(string source)
    {
        try
        {
            var tree = LuaSyntaxTree.ParseText(source, Options);
            var root = tree.GetRoot();
            var constants = new Constants();
            constants.Visit(root);
            var walker = new FactsWalker(tree, source, constants);
            walker.Visit(root);
            return walker.Facts;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Loretta терпима к ошибкам, но на совсем странном входе — запасной путь
            return LuaRegexScanner.Scan(source);
        }
    }

    // ================================================================== значения выражений

    /// <summary>Путь выражения: data.raw["item"]["x"] → [data, raw, item, x]; неизвестный ключ — «?».</summary>
    internal static List<string>? PathOf(ExpressionSyntax? expression, Constants constants)
    {
        switch (expression)
        {
            case IdentifierNameSyntax name:
                return [name.Name];
            case MemberAccessExpressionSyntax member when PathOf(member.Expression, constants) is { } head:
                head.Add(member.MemberName.Text);
                return head;
            case ElementAccessExpressionSyntax element when PathOf(element.Expression, constants) is { } head:
                head.Add(StringOf(element.KeyExpression, constants) ?? "?");
                return head;
            case ParenthesizedExpressionSyntax parenthesized:
                return PathOf(parenthesized.Expression, constants);
            default:
                return null;
        }
    }

    /// <summary>Строка, если выражение — литерал, константа файла или склейка известных строк.</summary>
    internal static string? StringOf(ExpressionSyntax? expression, Constants constants)
    {
        switch (expression)
        {
            case LiteralExpressionSyntax literal:
                return literal.Token.Value as string;
            case ParenthesizedExpressionSyntax parenthesized:
                return StringOf(parenthesized.Expression, constants);
            case BinaryExpressionSyntax binary when binary.OperatorToken.Text == "..":
                return StringOf(binary.Left, constants) is { } left && StringOf(binary.Right, constants) is { } right ? left + right : null;
            case IdentifierNameSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax:
                return PathOf(expression, constants) is { } path ? constants.String(string.Join('.', path)) : null;
            default:
                return null;
        }
    }

    internal static IReadOnlyList<ExpressionSyntax> Arguments(FunctionArgumentSyntax argument) => argument switch
    {
        ExpressionListFunctionArgumentSyntax list => list.Expressions.ToList(),
        StringFunctionArgumentSyntax text => [text.Expression],
        TableConstructorFunctionArgumentSyntax table => [table.TableConstructor],
        _ => [],
    };

    /// <summary>Ключи таблицы верхнего уровня: { a = …, ["b"] = … } → a, b.</summary>
    internal static List<string> Keys(TableConstructorExpressionSyntax table, Constants constants)
    {
        var keys = new List<string>();
        foreach (var field in table.Fields)
        {
            switch (field)
            {
                case IdentifierKeyedTableFieldSyntax keyed:
                    keys.Add(keyed.Identifier.Text);
                    break;
                case ExpressionKeyedTableFieldSyntax expressionKeyed when StringOf(expressionKeyed.Key, constants) is { } key:
                    keys.Add(key);
                    break;
            }
        }
        return keys;
    }

    /// <summary>Значение поля таблицы по имени: { type = "item" } → «item».</summary>
    internal static ExpressionSyntax? Field(TableConstructorExpressionSyntax table, string name)
    {
        foreach (var field in table.Fields)
            if (field is IdentifierKeyedTableFieldSyntax keyed && keyed.Identifier.Text == name) return keyed.Value;
        return null;
    }

    // ================================================================== константы файла

    /// <summary>
    /// Строковые константы и таблицы файла: local X = "…", X = "…", local t = { k = "…" } (→ «t.k»).
    /// Имя, которому присвоили разные значения, константой не считается.
    /// </summary>
    internal sealed class Constants : LuaSyntaxWalker
    {
        private readonly Dictionary<string, string?> strings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TableConstructorExpressionSyntax?> tables = new(StringComparer.Ordinal);

        public string? String(string name) => strings.GetValueOrDefault(name);
        public TableConstructorExpressionSyntax? Table(string name) => tables.GetValueOrDefault(name);

        public override void VisitLocalVariableDeclarationStatement(LocalVariableDeclarationStatementSyntax node)
        {
            var values = node.EqualsValues?.Values;
            for (var i = 0; i < node.Names.Count && values is not null && i < values.Value.Count; i++)
                Remember(node.Names[i].Name, values.Value[i]);
            base.VisitLocalVariableDeclarationStatement(node);
        }

        public override void VisitAssignmentStatement(AssignmentStatementSyntax node)
        {
            var values = node.EqualsValues.Values;
            for (var i = 0; i < node.Variables.Count && i < values.Count; i++)
                if (PathOf(node.Variables[i], this) is { } path && !path.Contains("?"))
                    Remember(string.Join('.', path), values[i]);
            base.VisitAssignmentStatement(node);
        }

        private void Remember(string name, ExpressionSyntax value)
        {
            if (value is TableConstructorExpressionSyntax table)
            {
                tables[name] = tables.ContainsKey(name) ? null : table;
                foreach (var field in table.Fields)
                    if (field is IdentifierKeyedTableFieldSyntax keyed && keyed.Value is LiteralExpressionSyntax { Token.Value: string text })
                        Set(name + "." + keyed.Identifier.Text, text);
                return;
            }
            if (value is LiteralExpressionSyntax { Token.Value: string literal }) Set(name, literal);
            else if (strings.ContainsKey(name)) strings[name] = null;
        }

        private void Set(string name, string value) =>
            strings[name] = strings.TryGetValue(name, out var existing) && existing != value ? null : value;
    }

    // ================================================================== факты

    private sealed class FactsWalker(SyntaxTree tree, string source, Constants constants) : LuaSyntaxWalker
    {
        private readonly string[] lines = source.Split('\n');

        public LuaFacts Facts { get; } = new();

        private int LineOf(SyntaxNode node) => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;

        private string TextOf(int line)
        {
            var text = line >= 1 && line <= lines.Length ? lines[line - 1].Trim() : "";
            return text.Length > 120 ? text[..117] + "…" : text;
        }

        private string? Callee(PrefixExpressionSyntax expression) =>
            PathOf(expression, constants) is { } path ? string.Join('.', path) : null;

        public override void VisitFunctionCallExpression(FunctionCallExpressionSyntax node)
        {
            var callee = Callee(node.Expression);
            var args = Arguments(node.Argument);
            var line = LineOf(node);
            string? Arg(int i) => i < args.Count ? StringOf(args[i], constants) : null;

            switch (callee)
            {
                case "require" when Arg(0) is { } module:
                    Facts.Requires.Add((module, line));
                    break;
                case "remote.add_interface" when Arg(0) is { } iface:
                {
                    var table = args.Count > 1
                        ? args[1] as TableConstructorExpressionSyntax
                          ?? (PathOf(args[1], constants) is { } path ? constants.Table(string.Join('.', path)) : null)
                        : null;
                    Facts.Interfaces.Add((iface, table is null ? [] : Keys(table, constants), line));
                    break;
                }
                case "remote.call" when Arg(0) is { } iface && Arg(1) is { } function:
                    Facts.RemoteCalls.Add((iface, function, line));
                    break;
                case "script.on_event" when args.Count > 0:
                    foreach (var name in EventNames(args[0])) Facts.Events.Add((name, line));
                    break;
                case "script.on_init" or "script.on_load" or "script.on_configuration_changed" or "script.on_nth_tick":
                    Facts.Events.Add((callee[(callee.IndexOf('.') + 1)..], line));
                    break;
                case "data.extend" when args.Count > 1 && args[1] is TableConstructorExpressionSyntax prototypes:
                    Extend(prototypes);
                    break;
            }
            base.VisitFunctionCallExpression(node);
        }

        /// <summary>data:extend({ … }).</summary>
        public override void VisitMethodCallExpression(MethodCallExpressionSyntax node)
        {
            if (Callee(node.Expression) == "data" && node.Identifier.Text == "extend"
                && Arguments(node.Argument) is [TableConstructorExpressionSyntax prototypes, ..])
                Extend(prototypes);
            base.VisitMethodCallExpression(node);
        }

        private void Extend(TableConstructorExpressionSyntax prototypes)
        {
            foreach (var field in prototypes.Fields)
            {
                if (field is not UnkeyedTableFieldSyntax { Value: TableConstructorExpressionSyntax prototype }) continue;
                if (StringOf(Field(prototype, "type"), constants) is { } type && StringOf(Field(prototype, "name"), constants) is { } name)
                    Facts.Defines.Add(($"{type}/{name}", LineOf(prototype)));
            }
        }

        private IEnumerable<string> EventNames(ExpressionSyntax argument)
        {
            var values = argument is TableConstructorExpressionSyntax table
                ? table.Fields.OfType<UnkeyedTableFieldSyntax>().Select(f => f.Value)
                : [argument];
            foreach (var value in values)
                if (PathOf(value, constants) is [.., var last] path)
                    yield return path is ["defines", "events", _] ? last : string.Join('.', path);
        }

        public override void VisitElementAccessExpression(ElementAccessExpressionSyntax node)
        {
            Access(node);
            base.VisitElementAccessExpression(node);
        }

        public override void VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            Access(node);
            base.VisitMemberAccessExpression(node);
        }

        /// <summary>data.raw.тип.имя, script.active_mods[…], mods[…], remote.interfaces[…].</summary>
        private void Access(PrefixExpressionSyntax node)
        {
            if (PathOf(node, constants) is not { } path) return;
            switch (path)
            {
                case ["data", "raw", var type, var name] when type != "?" && name != "?":
                {
                    var line = LineOf(node);
                    Facts.RawAccess.Add(($"{type}/{name}", line, TextOf(line)));
                    break;
                }
                case ["script" or "game", "active_mods", var mod] when mod != "?":
                    Facts.ModGuards.Add(mod);
                    break;
                case ["mods", var mod] when mod != "?":
                    Facts.ModGuards.Add(mod);
                    break;
                case ["remote", "interfaces", var iface] when iface != "?":
                    Facts.InterfaceGuards.Add(iface);
                    break;
            }
        }

        /// <summary>X = script.generate_event_name().</summary>
        public override void VisitLocalVariableDeclarationStatement(LocalVariableDeclarationStatementSyntax node)
        {
            if (node.EqualsValues?.Values is { } values)
                for (var i = 0; i < node.Names.Count && i < values.Count; i++)
                    if (values[i] is FunctionCallExpressionSyntax call && Callee(call.Expression) == "script.generate_event_name")
                        Facts.CustomEvents.Add((node.Names[i].Name, LineOf(node)));
            base.VisitLocalVariableDeclarationStatement(node);
        }

        public override void VisitAssignmentStatement(AssignmentStatementSyntax node)
        {
            var values = node.EqualsValues.Values;
            for (var i = 0; i < node.Variables.Count && i < values.Count; i++)
                if (values[i] is FunctionCallExpressionSyntax call && Callee(call.Expression) == "script.generate_event_name"
                    && PathOf(node.Variables[i], constants) is { } path)
                    Facts.CustomEvents.Add((string.Join('.', path), LineOf(node)));
            base.VisitAssignmentStatement(node);
        }
    }
}
