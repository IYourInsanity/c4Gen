using Loretta.CodeAnalysis;
using Loretta.CodeAnalysis.Lua;
using Loretta.CodeAnalysis.Lua.Syntax;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>Ссылка прототипа мода на чужой прототип: рецепт из чужих предметов, технология после чужой технологии.</summary>
/// <param name="Target">«item/имя», «fluid/имя», «technology/имя», «recipe/имя» (для предметов тип уточняется по владельцу).</param>
/// <param name="What">Что ссылается: «рецепт my-plate», «технология my-tech».</param>
public sealed record ContentLink(string Target, string File, int Line, string What);

/// <summary>
/// «Дополняет»: мод добавляет своё на базе чужого — рецепты с чужими ингредиентами и результатами, технологии
/// с чужими пререквизитами, открывающие чужие рецепты или изучаемые чужими пакетами науки.
/// Разбор data:extend в файлах стадии данных; форматы рецептов 1.1 (normal/expensive, {"имя", 5}) и 2.0 ({type, name, amount}).
/// </summary>
public static class ContentLinks
{
    private static readonly LuaParseOptions Options = new(LuaSyntaxOptions.Lua52);
    private static readonly string[] DataStages = ["data.lua", "data-updates.lua", "data-final-fixes.lua"];

    /// <summary>Типы-предметы: на них ссылаются ингредиенты с type = "item" (или без type).</summary>
    public static readonly HashSet<string> ItemTypes = new(StringComparer.Ordinal)
    {
        "item", "ammo", "capsule", "gun", "armor", "module", "tool", "repair-tool", "item-with-entity-data", "rail-planner",
        "selection-tool", "blueprint", "blueprint-book", "deconstruction-item", "upgrade-item", "item-with-label",
        "item-with-inventory", "item-with-tags", "spidertron-remote", "space-platform-starter-pack",
    };

    public static List<ContentLink> Scan(Mod mod)
    {
        var links = new List<ContentLink>();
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

        var files = DataStages.SelectMany(entry => ModLinter.StageFiles(mod, entry, Tree)).Distinct(StringComparer.Ordinal).ToList();
        foreach (var file in files)
        {
            if (Tree(file) is not { } tree) continue;
            var root = tree.GetRoot();
            var constants = new LuaScanner.Constants();
            constants.Visit(root);
            int Line(SyntaxNode node) => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
            string? Str(ExpressionSyntax? e) => LuaScanner.StringOf(e, constants);

            foreach (var prototype in DataLinter.Prototypes(root))
            {
                var type = Str(LuaScanner.Field(prototype, "type"));
                var name = Str(LuaScanner.Field(prototype, "name"));
                if (type is null || name is null) continue;
                void Link(string target, SyntaxNode at, string kind) => links.Add(new ContentLink(target, mod.Evidence(file), Line(at), $"{kind} {name}"));

                if (type == "recipe")
                {
                    // 2.0: ingredients/results; 1.1: то же, плюс result и варианты normal/expensive
                    var bodies = new List<TableConstructorExpressionSyntax> { prototype };
                    foreach (var variant in new[] { "normal", "expensive" })
                        if (LuaScanner.Field(prototype, variant) is TableConstructorExpressionSyntax body) bodies.Add(body);
                    foreach (var body in bodies)
                    {
                        foreach (var list in new[] { "ingredients", "results" })
                            if (LuaScanner.Field(body, list) is TableConstructorExpressionSyntax entries)
                                foreach (var (target, at) in Entries(entries, Str)) Link(target, at, "рецепт");
                        if (Str(LuaScanner.Field(body, "result")) is { } result) Link("item/" + result, body, "рецепт");
                    }
                }
                else if (type == "technology")
                {
                    if (LuaScanner.Field(prototype, "prerequisites") is TableConstructorExpressionSyntax prerequisites)
                        foreach (var value in Values(prerequisites))
                            if (Str(value) is { } tech) Link("technology/" + tech, value, "технология");
                    if (LuaScanner.Field(prototype, "effects") is TableConstructorExpressionSyntax effects)
                        foreach (var effect in Values(effects).OfType<TableConstructorExpressionSyntax>())
                            if (Str(LuaScanner.Field(effect, "type")) == "unlock-recipe" && Str(LuaScanner.Field(effect, "recipe")) is { } recipe)
                                Link("recipe/" + recipe, effect, "технология");
                    if (LuaScanner.Field(prototype, "unit") is TableConstructorExpressionSyntax unit
                        && LuaScanner.Field(unit, "ingredients") is TableConstructorExpressionSyntax packs)
                        foreach (var (target, at) in Entries(packs, Str)) Link(target, at, "технология");
                }
            }
        }
        return links;
    }

    /// <summary>{ {type="item", name="x", amount=1}, {"x", 5}, {type="fluid", name="water"} } → «item/x», «fluid/water».</summary>
    private static IEnumerable<(string Target, SyntaxNode At)> Entries(TableConstructorExpressionSyntax list, Func<ExpressionSyntax?, string?> str)
    {
        foreach (var entry in Values(list).OfType<TableConstructorExpressionSyntax>())
        {
            var name = str(LuaScanner.Field(entry, "name")) ?? Values(entry).Select(str).FirstOrDefault(v => v is not null);
            if (name is null) continue;
            var type = str(LuaScanner.Field(entry, "type")) == "fluid" ? "fluid" : "item";
            yield return ($"{type}/{name}", entry);
        }
    }

    private static IEnumerable<ExpressionSyntax> Values(TableConstructorExpressionSyntax table) =>
        table.Fields.OfType<UnkeyedTableFieldSyntax>().Select(f => f.Value);
}
