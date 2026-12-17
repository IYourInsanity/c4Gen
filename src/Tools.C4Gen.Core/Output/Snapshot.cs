using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Output;

/// <summary>Сырой разбор проектов — для отладки правил (--json).</summary>
public static class Snapshot
{
    public static string Serialize(IEnumerable<ProjectInfo> projects) =>
        JsonSerializer.Serialize(
            projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => new
            {
                p.Name,
                p.RelativePath,
                p.SolutionFolder,
                Kind = p.Kind.ToString(),
                p.TargetFramework,
                p.InSolution,
                p.LoadedWithMsBuild,
                C4 = p.C4Properties,
                References = p.ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r)).Order(StringComparer.OrdinalIgnoreCase),
                p.Packages,
                SourceFiles = p.SourceFiles.Count,
                Facts = p.Facts
                    .GroupBy(f => f.Kind.ToString())
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(f => f.Detail is null ? f.Value : $"{f.Value} [{f.Detail}]").Distinct().Order(StringComparer.Ordinal).ToList()),
            }),
            C4GenConfig.JsonOptions);
}
