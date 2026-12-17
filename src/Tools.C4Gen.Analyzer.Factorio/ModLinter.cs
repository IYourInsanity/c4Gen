using System.Collections.Immutable;
using Loretta.CodeAnalysis;
using Loretta.CodeAnalysis.Lua;
using Loretta.CodeAnalysis.Lua.Syntax;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>Находка линтера мода (ещё без привязки к фрагменту).</summary>
public sealed record LintFinding(string Rule, string Severity, string Message, string File, int Line, string Key, string? HelpUrl = null);

/// <summary>
/// Правила кода мода по документации Factorio — этап 1: рассинхронизация и жизненный цикл control-стадии (FAC101–FAC106).
/// Работает по синтаксическому дереву и областям видимости Loretta (Script/IVariable), без исполнения.
/// Часть правил — эвристики: статический разбор не видит, что делается во время игры; это сказано в сообщениях.
/// </summary>
public static class ModLinter
{
    private const string Lifecycle = "https://lua-api.factorio.com/latest/auxiliary/data-lifecycle.html";
    private const string Storage = "https://lua-api.factorio.com/latest/auxiliary/storage.html";
    private const string Desync = "https://wiki.factorio.com/Desynchronization";
    private const string Libraries = "https://lua-api.factorio.com/latest/auxiliary/libraries.html";

    private static readonly LuaParseOptions Options = new(LuaSyntaxOptions.Lua52);

    /// <summary>Глобалы движка: запись в их поля — не «состояние мода вне storage».</summary>
    internal static readonly HashSet<string> EngineGlobals = new(StringComparer.Ordinal)
    {
        "storage", "global", "script", "game", "remote", "commands", "settings", "rendering", "defines", "helpers", "prototypes",
        "data", "mods", "log", "localised_print", "serpent", "table", "string", "math", "util", "_ENV", "package", "require",
    };

    private static readonly HashSet<string> Registrations = new(StringComparer.Ordinal)
    {
        "script.on_event", "script.on_nth_tick", "script.on_configuration_changed",
    };

    public static List<LintFinding> Check(Mod mod)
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

        var control = ControlFiles(mod, Tree);
        var is20 = IsFactorio2(mod.FactorioVersion);
        var hasOnLoad = false;
        var registrationsInFunctions = new List<(string File, int Line)>();

        foreach (var file in mod.LuaFiles.Keys)
        {
            if (Tree(file) is not { } tree) continue;
            var script = new Script(ImmutableArray.Create(tree));
            var root = tree.GetRoot();
            var isControl = control.Contains(file);
            var reported = new HashSet<string>(StringComparer.Ordinal);
            int LineOf(SyntaxNode node) => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
            void Add(string rule, string severity, string message, SyntaxNode node, string key, string? help) =>
                findings.Add(new LintFinding(rule, severity, message, mod.Evidence(file), LineOf(node), $"{mod.Name}|{file}|{key}", help));

            // ---- FAC104: библиотеки, которых в Factorio нет; свой seed генератора
            foreach (var member in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                if (member.Expression is not IdentifierNameSyntax { Name: var library } || !IsGlobal(script, (IdentifierNameSyntax)member.Expression)) continue;
                var name = $"{library}.{member.MemberName.Text}";
                if (library is "os" or "io" && reported.Add("FAC104|" + library))
                    Add("FAC104", "Error", $"{name}: библиотеки {library} в Factorio нет — вызов упадёт.", member, library, Libraries);
                else if (name == "math.randomseed" && reported.Add("FAC104|seed"))
                    Add("FAC104", "Warning", "math.randomseed: генератор Factorio детерминирован и общий для всех; свой seed ломает воспроизводимость. Для своей случайности — game.create_random_generator().", member, "seed", Libraries);
            }

            // ---- FAC105: global ↔ storage по версии игры
            foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (!IsGlobal(script, id)) continue;
                if (is20 && id.Name == "global" && reported.Add("FAC105"))
                    Add("FAC105", "Error", "global в моде для Factorio 2.0: таблица переименована в storage — данные не сохранятся, а обращение упадёт.", id, "global", Storage);
                else if (!is20 && mod.FactorioVersion is not null && id.Name == "storage" && reported.Add("FAC105"))
                    Add("FAC105", "Error", $"storage в моде для Factorio {mod.FactorioVersion}: до 2.0 таблица называлась global.", id, "storage", Storage);
            }

            if (!isControl) continue;

            // ---- FAC106: game на верхнем уровне control — его ещё нет
            foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                if (id.Name is "game" or "rendering" && IsGlobal(script, id) && EnclosingFunction(id) is null && reported.Add("FAC106|" + id.Name))
                    Add("FAC106", "Error", $"{id.Name} на верхнем уровне control: при загрузке control.lua его ещё нет — обращайтесь в on_init, on_configuration_changed или в событиях.", id, id.Name, Lifecycle);

            // ---- обработчики on_load и регистрации событий
            var onLoadBodies = new List<SyntaxNode>();
            foreach (var call in root.DescendantNodes().OfType<FunctionCallExpressionSyntax>())
            {
                var callee = LuaScanner.PathOf(call.Expression, Empty) is { } path ? string.Join('.', path) : null;
                if (callee == "script.on_load")
                {
                    hasOnLoad = true;
                    if (LuaScanner.Arguments(call.Argument) is [var handler, ..] && FunctionOf(script, handler) is { } body) onLoadBodies.Add(body);
                }
                else if (callee is not null && Registrations.Contains(callee) && EnclosingFunction(call) is not null)
                {
                    registrationsInFunctions.Add((mod.Evidence(file), LineOf(call)));
                }
            }

            // ---- FAC102: on_load только восстанавливает локальное из storage и перерегистрирует события
            foreach (var body in onLoadBodies)
            {
                foreach (var assignment in body.DescendantNodes().OfType<AssignmentStatementSyntax>())
                    foreach (var target in assignment.Variables)
                        if (RootName(target) is "storage" or "global" && reported.Add($"FAC102|{LineOf(assignment)}"))
                            Add("FAC102", "Error", "on_load меняет storage: он вызывается не у всех игроков (только при загрузке сохранения) — это рассинхронизация.", assignment, $"onload-write-{LineOf(assignment)}", Lifecycle);
                foreach (var id in body.DescendantNodes().OfType<IdentifierNameSyntax>())
                    if (id.Name is "game" or "rendering" && IsGlobal(script, id) && reported.Add("FAC102|" + id.Name))
                        Add("FAC102", "Error", $"on_load обращается к {id.Name}: в on_load состояние игры недоступно и менять его нельзя.", id, "onload-" + id.Name, Lifecycle);
            }

            // ---- FAC101: состояние мода вне storage (переменные файла, которые меняют обработчики)
            var writes = new Dictionary<IVariable, List<SyntaxNode>>();
            void Write(IdentifierNameSyntax rootId, SyntaxNode at, ExpressionSyntax? value)
            {
                if (script.GetVariable(rootId) is not { } variable || !IsFileState(variable)) return;
                if (EnclosingFunction(at) is not { } function) return;                 // верхний уровень — один раз при загрузке, у всех одинаково
                if (value is not null && ReadsPersistent(value)) return;               // кэш из storage — разрешённый приём
                if (onLoadBodies.Contains(function)) return;                            // on_load восстанавливает локальные кэши — это его работа
                if (!writes.TryGetValue(variable, out var list)) writes[variable] = list = [];
                list.Add(at);
            }
            foreach (var assignment in root.DescendantNodes().OfType<AssignmentStatementSyntax>())
            {
                var values = assignment.EqualsValues.Values;
                for (var i = 0; i < assignment.Variables.Count; i++)
                    if (RootIdentifier(assignment.Variables[i]) is { } rootId)
                        Write(rootId, assignment, i < values.Count ? values[i] : null);
            }
            foreach (var call in root.DescendantNodes().OfType<FunctionCallExpressionSyntax>())
            {
                var callee = LuaScanner.PathOf(call.Expression, Empty) is { } path ? string.Join('.', path) : null;
                if (callee is "table.insert" or "table.remove" && LuaScanner.Arguments(call.Argument) is [var first, ..] && RootIdentifier(first) is { } rootId)
                    Write(rootId, call, null);
            }
            foreach (var (variable, places) in writes)
            {
                var first = places.MinBy(p => p.Span.Start)!;
                Add("FAC101", "Warning",
                    $"«{variable.Name}» — переменная уровня файла, её меняют обработчики ({places.Count} мест): это состояние не сохраняется и у подключившегося игрока будет другим — рассинхронизация. " +
                    "Храните в storage; если это кэш, восстанавливаемый в on_load из storage, — находку можно игнорировать.",
                    first, "state-" + variable.Name, Desync);
            }
        }

        // ---- FAC103: события регистрируются внутри функций, а on_load их не повторяет
        if (!hasOnLoad && registrationsInFunctions.Count > 0)
        {
            var (file, line) = registrationsInFunctions[0];
            findings.Add(new LintFinding("FAC103", "Warning",
                $"События регистрируются внутри функций ({registrationsInFunctions.Count} мест), а script.on_load нет: после загрузки сохранения регистрации не будет у одних игроков и будет у других — рассинхронизация. " +
                "Повторите условные регистрации в on_load по данным из storage.",
                file, line, $"{mod.Name}|conditional-events", Lifecycle));
        }
        return findings;
    }

    // ================================================================== файлы control-стадии

    /// <summary>control.lua и всё, что он подключает через require (свои файлы мода).</summary>
    internal static HashSet<string> ControlFiles(Mod mod, Func<string, SyntaxTree?> tree) => StageFiles(mod, "control.lua", tree);

    /// <summary>Файл этапа (control.lua, data.lua, data-updates.lua…) и всё, что он подключает через require.</summary>
    internal static HashSet<string> StageFiles(Mod mod, string entry, Func<string, SyntaxTree?> tree)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        if (mod.LuaFiles.ContainsKey(entry)) queue.Enqueue(entry);
        while (queue.Count > 0)
        {
            var file = queue.Dequeue();
            if (!result.Add(file) || tree(file) is not { } parsed) continue;
            foreach (var (module, _) in LuaScanner.Scan(mod.LuaFiles[file]).Requires)
                if (ResolveRequire(mod, module) is { } target && !result.Contains(target)) queue.Enqueue(target);
        }
        return result;
    }

    /// <summary>require("scripts.gui"), require("__мод__/scripts/gui") → scripts/gui.lua (или …/init.lua? — в Factorio нет, только файл).</summary>
    internal static string? ResolveRequire(Mod mod, string module)
    {
        var path = module;
        if (path.StartsWith("__", StringComparison.Ordinal))
        {
            var end = path.IndexOf("__", 2, StringComparison.Ordinal);
            if (end < 0 || path[2..end] != mod.Name) return null; // чужой мод
            path = path[(end + 2)..].TrimStart('/');
        }
        if (path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        path = path.Replace('.', '/') + ".lua";
        return mod.LuaFiles.ContainsKey(path) ? path : null;
    }

    // ================================================================== синтаксис и области видимости

    private static readonly LuaScanner.Constants Empty = new();

    private static bool IsGlobal(Script script, IdentifierNameSyntax id) =>
        script.GetVariable(id) is { Kind: VariableKind.Global };

    /// <summary>Переменная файла (local на верхнем уровне) или глобальная мода (не движка).</summary>
    private static bool IsFileState(IVariable variable) =>
        variable.Kind switch
        {
            VariableKind.Local => variable.ContainingScope?.Kind == ScopeKind.File,
            VariableKind.Global => !EngineGlobals.Contains(variable.Name),
            _ => false,
        };

    internal static SyntaxNode? EnclosingFunction(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
            if (current is AnonymousFunctionExpressionSyntax or LocalFunctionDeclarationStatementSyntax or FunctionDeclarationStatementSyntax)
                return current;
        return null;
    }

    /// <summary>Функция-обработчик: function() … end прямо в вызове или имя local function / local f = function.</summary>
    internal static SyntaxNode? FunctionOf(Script script, ExpressionSyntax handler)
    {
        if (handler is AnonymousFunctionExpressionSyntax anonymous) return anonymous;
        if (handler is not IdentifierNameSyntax name || script.GetVariable(name)?.Declaration is not { } declaration) return null;
        for (var current = declaration; current is not null; current = current.Parent)
        {
            if (current is LocalFunctionDeclarationStatementSyntax local) return local;
            if (current is LocalVariableDeclarationStatementSyntax variable)
                return variable.EqualsValues?.Values.OfType<AnonymousFunctionExpressionSyntax>().FirstOrDefault();
        }
        return null;
    }

    private static IdentifierNameSyntax? RootIdentifier(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax id => id,
        MemberAccessExpressionSyntax member => RootIdentifier(member.Expression),
        ElementAccessExpressionSyntax element => RootIdentifier(element.Expression),
        ParenthesizedExpressionSyntax parenthesized => RootIdentifier(parenthesized.Expression),
        _ => null,
    };

    private static string? RootName(ExpressionSyntax expression) => RootIdentifier(expression)?.Name;

    /// <summary>Значение читает сохраняемое состояние (storage/global) — значит, это кэш, а не своё состояние.</summary>
    private static bool ReadsPersistent(ExpressionSyntax value) =>
        value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id => id.Name is "storage" or "global");

    /// <summary>factorio_version «2.0»/«2.1»… → true; «1.1», «0.18», нет — false.</summary>
    internal static bool IsFactorio2(string? version) =>
        version is not null && Version.TryParse(version.Contains('.') ? version : version + ".0", out var v) && v.Major >= 2;
}
