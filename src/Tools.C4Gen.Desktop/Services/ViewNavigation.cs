using System.Text.Json;

namespace Tools.C4Gen.Desktop.Services;

public sealed record LikeC4View(string Id, string Title, string Source = "", string[]? Elements = null)
{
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
