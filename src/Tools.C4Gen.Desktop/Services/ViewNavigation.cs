using System.Text.Json;
using System.Text.RegularExpressions;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Desktop.Services;

public sealed partial record LikeC4View(string Id, string Title, string Source = "", string[]? Elements = null)
{
    [GeneratedRegex(@"\bview\s+([A-Za-z_][\w-]*)(?:\s+of\s+[\w.]+)?\s*\{", RegexOptions.Multiline)]
    private static partial Regex ViewPattern();

    [GeneratedRegex(@"\btitle\s+'((?:\\'|[^'])*)'")]
    private static partial Regex TitlePattern();

    // До экспорта читаем только объявления в коде. Позиции строк сохраняет ManualRefs.
    public static IEnumerable<LikeC4View> FromSource(string text, string source)
    {
        var code = ManualRefs.Code(text);
        foreach (Match match in ViewPattern().Matches(code))
        {
            var id = match.Groups[1].Value;
            var start = match.Index + match.Length;
            var end = code.IndexOf('}', start);
            var body = text[start..(end < 0 ? text.Length : end)];
            var title = TitlePattern().Matches(body).Cast<Match>()
                .FirstOrDefault(t => code[start + t.Index] == 't');
            yield return new LikeC4View(id, title?.Groups[1].Value.Replace("\\'", "'") ?? id, source);
        }
    }

    public static LikeC4View[] FromExport(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("views").EnumerateObject().Select(item =>
        {
            var view = item.Value;
            string? Field(JsonElement obj, string name) =>
                obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var elements = view.GetProperty("nodes").EnumerateArray()
                .SelectMany(node => new[] { Field(node, "id"), Field(node, "title") })
                .OfType<string>().Distinct().ToArray();
            return new LikeC4View(item.Name, Field(view, "title") ?? item.Name, Field(view, "sourcePath") ?? "", elements);
        }).ToArray();
    }
}

public static class ViewNavigation
{
    public static Uri Open(Uri root, string? id, bool useHash)
    {
        if (id is null) return root;
        var route = $"view/{Uri.EscapeDataString(id)}/";
        return new Uri(root, useHash ? "#/" + route : route);
    }

    public static string? Read(Uri root, Uri page, bool useHash)
    {
        if (!page.IsAbsoluteUri || page.Scheme != root.Scheme || page.Authority != root.Authority) return null;
        if (useHash && page.AbsolutePath != root.AbsolutePath) return null;
        var path = useHash ? page.Fragment.Split('?')[0] : page.AbsolutePath;
        var prefix = useHash ? "#/view/" : new Uri(root, "view/").AbsolutePath;
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var id = Uri.UnescapeDataString(path[prefix.Length..].TrimEnd('/'));
        return id.Length == 0 || id.Contains('/') ? null : id;
    }
}
