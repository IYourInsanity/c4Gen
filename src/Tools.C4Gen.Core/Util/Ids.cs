using System.Text.RegularExpressions;

namespace Tools.C4Gen.Util;

/// <summary>Превращает имена проектов/папок в валидные и стабильные идентификаторы LikeC4.</summary>
public static class Ids
{
    private static readonly Regex WordBoundary = new(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.Compiled);
    private static readonly Regex NonId = new(@"[^A-Za-z0-9]+", RegexOptions.Compiled);

    /// <summary>
    /// Ключевые слова грамматики LikeC4 (в нижнем регистре) + слова свойств стилей.
    /// Элемент с таким id ломает парсер (пример: компонент «Variant» → id variant).
    /// «node» сюда не входит: грамматика LikeC4 явно принимает его как идентификатор (правило Id),
    /// а с ним система и тег анализатора node получали id «node_».
    /// </summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "likec4lib", "icons", "icon", "specification", "element", "title", "description", "technology", "notation",
        "summary", "deploymentnode", "deployment", "instance", "instanceof", "tag", "tags", "color", "relationship",
        "import", "from", "model", "extend", "extends", "metadata", "views", "view", "of", "dynamic", "variant",
        "sequence", "diagram", "order", "routing", "spline", "ortho", "topbottom", "leftright", "bottomtop",
        "rightleft", "rank", "same", "min", "max", "source", "sink", "group", "include", "exclude", "global",
        "predicate", "style", "stylegroup", "autolayout", "notes", "navigateto", "with", "where", "not", "or",
        "and", "is", "kind", "opt", "par", "parallel", "loop", "when", "if", "else", "break", "try", "catch",
        "finally", "alt", "diff", "includeancestors", "link", "links", "shape", "opacity", "border", "multiple",
        "size", "padding", "textsize", "line", "head", "tail", "this", "it", "self", "true", "false", "none",
        "dashed", "solid", "dotted", "parent", "children", "descendants", "ancestors", "expanded",
        "nodes", "edge", "edges", "participant", "default",
    };

    internal static bool IsReserved(string id) => Reserved.Contains(id);

    public static string ToId(string raw)
    {
        var s = WordBoundary.Replace(raw.Trim(), "_");
        s = NonId.Replace(s, "_").Trim('_').ToLowerInvariant();
        if (s.Length == 0) s = "element";
        if (char.IsDigit(s[0])) s = "n" + s;
        if (Reserved.Contains(s)) s += "_";
        return s;
    }

    public static string Unique(string id, HashSet<string> used)
    {
        var candidate = id;
        var i = 2;
        while (!used.Add(candidate)) candidate = $"{id}_{i++}";
        return candidate;
    }
}
