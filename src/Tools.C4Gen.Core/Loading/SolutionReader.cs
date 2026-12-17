using System.Text.RegularExpressions;
using System.Xml.Linq;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Loading;

public sealed record SolutionEntry(string FullPath, string Folder, string Solution = "");

/// <summary>Читает список проектов и папок решения из .slnx (XML) или классического .sln.</summary>
public static class SolutionReader
{
    private const string SolutionFolderType = "2150E333-8FDC-42A3-9474-1A3956D46DE8";

    private static readonly Regex SlnProject = new(
        @"^Project\(""\{(?<type>[^}]+)\}""\)\s*=\s*""(?<name>[^""]*)""\s*,\s*""(?<path>[^""]*)""\s*,\s*""\{(?<guid>[^}]+)\}""",
        RegexOptions.Multiline);

    private static readonly Regex SlnNested = new(@"^\s*\{(?<child>[^}]+)\}\s*=\s*\{(?<parent>[^}]+)\}", RegexOptions.Multiline);

    public static IReadOnlyList<SolutionEntry> Read(string solutionPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        var entries = Path.GetExtension(solutionPath).Equals(".slnx", StringComparison.OrdinalIgnoreCase)
            ? ReadSlnx(solutionPath, dir)
            : ReadSln(solutionPath, dir);
        var solution = Path.GetFileNameWithoutExtension(solutionPath);
        return entries
            .GroupBy(e => e.FullPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First() with { Solution = solution })
            .ToList();
    }

    /// <summary>Проект без солюшена: одна запись; папка решения — путь проекта относительно папки профиля.</summary>
    public static IReadOnlyList<SolutionEntry> ReadProject(string projectPath, string rootDir, string solutionName)
    {
        var full = Path.GetFullPath(projectPath);
        var folder = Path.GetRelativePath(rootDir, Path.GetDirectoryName(full)!);
        folder = folder == "." || folder.StartsWith("..", StringComparison.Ordinal) ? "" : Path.GetDirectoryName(folder)?.Replace('\\', '/') ?? "";
        return [new SolutionEntry(full, folder, solutionName)];
    }

    private static List<SolutionEntry> ReadSlnx(string path, string dir)
    {
        var doc = XDocument.Load(path);
        var result = new List<SolutionEntry>();
        foreach (var project in doc.Descendants().Where(e => e.Name.LocalName == "Project"))
        {
            var relative = (string?)project.Attribute("Path");
            if (string.IsNullOrWhiteSpace(relative) || !relative.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) continue;

            var folder = project.Parent?.Name.LocalName == "Folder"
                ? ((string?)project.Parent.Attribute("Name") ?? "").Trim('/')
                : "";
            result.Add(new SolutionEntry(Paths.Combine(dir, relative), folder));
        }
        return result;
    }

    private static List<SolutionEntry> ReadSln(string path, string dir)
    {
        var text = File.ReadAllText(path);
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var projects = new List<(string Guid, string Path)>();

        foreach (Match m in SlnProject.Matches(text))
        {
            var guid = m.Groups["guid"].Value;
            if (m.Groups["type"].Value.Equals(SolutionFolderType, StringComparison.OrdinalIgnoreCase))
                folders[guid] = m.Groups["name"].Value;
            else if (m.Groups["path"].Value.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
                projects.Add((guid, m.Groups["path"].Value));
        }

        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = text.IndexOf("GlobalSection(NestedProjects)", StringComparison.Ordinal);
        if (start >= 0)
        {
            var end = text.IndexOf("EndGlobalSection", start, StringComparison.Ordinal);
            var section = end > start ? text[start..end] : text[start..];
            foreach (Match m in SlnNested.Matches(section))
                parents[m.Groups["child"].Value] = m.Groups["parent"].Value;
        }

        string FolderPath(string guid)
        {
            var parts = new List<string>();
            var current = guid;
            for (var guard = 0; guard < 32 && parents.TryGetValue(current, out var parent) && folders.TryGetValue(parent, out var name); guard++)
            {
                parts.Insert(0, name);
                current = parent;
            }
            return string.Join('/', parts);
        }

        return projects.Select(p => new SolutionEntry(Paths.Combine(dir, p.Path), FolderPath(p.Guid))).ToList();
    }
}
