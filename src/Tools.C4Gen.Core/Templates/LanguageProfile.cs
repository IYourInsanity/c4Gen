namespace Tools.C4Gen.Templates;

public sealed record LanguageProfile(string Id, IReadOnlyList<string> Extensions,
    string Comment, string Strings, bool Indent = false, string? BlockStart = null, string? BlockEnd = null)
{
    public static LanguageProfile CSharp { get; } = new("cs", [".cs"], "//", "\"'", false, "/*", "*/");
    public static LanguageProfile TypeScript { get; } = new("ts", [".ts"], "//", "\"'`", false, "/*", "*/");
    public static LanguageProfile Tsx { get; } = TypeScript with { Id = "tsx", Extensions = [".tsx"] };

    public static LanguageProfile? ForTemplate(string path)
    {
        if (!path.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)) return null;
        var extension = Path.GetExtension(path[..^4]);
        return new[] { CSharp, TypeScript, Tsx }.FirstOrDefault(p =>
            p.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase));
    }
}

public sealed record TextSpan(int Start, int Length, int Line);
public sealed record TemplateMismatch(int Line, string Expected, string Actual);
public sealed record TemplateMatch(IReadOnlyDictionary<string, string> Names,
    IReadOnlyDictionary<string, TextSpan> Parts, TemplateMismatch? Mismatch);
