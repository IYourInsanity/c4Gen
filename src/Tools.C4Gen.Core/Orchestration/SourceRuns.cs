using System.Security.Cryptography;
using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Orchestration;

public sealed record SourceUnit(string Name, string Path, string Kind, string? Element, string? Reason);

/// <summary>Index — индекс в sources, -1 — отдельная строка «По соглашениям» данного анализатора.</summary>
public sealed record SourceRun(int Index, string Analyzer, string Path, string? Kind,
    int Files, int Units, int Containers, int Libraries, int Excluded, string? Nothing, List<SourceUnit> UnitsList)
{
    public string? Fingerprint { get; init; }

    /// <summary>Поля строки без позиции в списке и вычисляемого DisplayId.</summary>
    public static string FingerprintOf(SourceConfig source) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            source.Id, source.Analyzer, source.Kind, source.Path, source.System, source.Exclude, source.Enabled,
        })));
}

/// <summary>Привязка результата к каждой исходной маске источника. Общий проект виден в каждом своём источнике.</summary>
internal static class SourceRuns
{
    private static readonly StringComparer PathsComparer = StringComparer.OrdinalIgnoreCase;

    internal static void Collect(AnalysisResult analysis, IReadOnlyList<DetectedAnalyzer> analyzers,
        IReadOnlyList<NativeImporter.Input> natives, IReadOnlyDictionary<string, C4Element>? byRef)
    {
        var config = analysis.Config;
        var diag = analysis.Diagnostics;
        var root = analysis.RootDir;
        var baseDir = string.IsNullOrEmpty(config.BaseDirectory) ? root : config.BaseDirectory;
        string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
        var result = diag.SourceRuns;
        result.Clear();
        var sources = config.Sources.Select((source, index) => (source, index)).ToList();
        var ids = sources.Select(x => x.source.Analyzer).Concat(analyzers.Where(a => a.Enabled).Select(a => a.Id))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var dotnet = PathsComparer.Equals(id, FragmentBridge.AnalyzerId);
            var participant = analyzers.FirstOrDefault(a => PathsComparer.Equals(a.Id, id));
            var fragment = natives.FirstOrDefault(i => PathsComparer.Equals(i.Fragment.Analyzer.Id, id))?.Fragment;
            var units = new Dictionary<string, SourceUnit>(PathsComparer);
            var claimed = new HashSet<string>(PathsComparer);
            var inputs = new HashSet<string>(PathsComparer);
            if (dotnet)
            {
                foreach (var p in analysis.Projects.Values)
                {
                    var reason = diag.ExcludedPaths.GetValueOrDefault(p.FullPath);
                    var owner = analysis.Model.ContainerOfProject.GetValueOrDefault(p.FullPath);
                    var kind = reason is not null ? "excluded" : p.IsDeployable && owner is not null ? "container" : "library";
                    units[p.FullPath] = new SourceUnit(p.Name, Relative(p.FullPath), kind, owner?.Fqn, reason);
                }
                foreach (var paths in diag.InputProjects.Values)
                foreach (var path in paths.Where(p => !units.ContainsKey(p)))
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    units[path] = new SourceUnit(name, Relative(path), "excluded", null,
                        diag.Excluded.GetValueOrDefault(name) ?? "проект не загружен");
                }
            }
            else if (fragment is not null)
            {
                var origins = fragment.Elements.SelectMany(e => e.Units.Select(u => (Unit: u, Element: e.Id)))
                    .ToLookup(x => x.Unit, x => x.Element, StringComparer.Ordinal);
                var dir = fragment.Root is { Length: > 0 } at && Path.IsPathRooted(at) ? at : root;
                if (fragment.Extensions.TryGetValue(fragment.Analyzer.Id + ".excluded", out var excluded)
                    && excluded.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var pair in excluded.EnumerateObject())
                        if (pair.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                            units["excluded:" + pair.Name] = new SourceUnit(pair.Value.GetString()!, Relative(Paths.Combine(dir, pair.Name)),
                                "excluded", null, "исключено маской");
                }
                foreach (var unit in fragment.Units)
                {
                    var file = string.IsNullOrEmpty(unit.Path) ? "" : Paths.Combine(dir, unit.Path);
                    var element = origins[unit.Id].Select(key => byRef?.GetValueOrDefault(key)).OfType<C4Element>()
                        .FirstOrDefault(e => e.Kind == "container");
                    var kind = element is not null ? "container" : unit.Kind is "library" or "workspace" ? "library" : "other";
                    units[unit.Id] = new SourceUnit(unit.Name, file.Length == 0 ? "" : Relative(file), kind, element?.Fqn, null);
                }
            }

            foreach (var (source, index) in sources.Where(x => PathsComparer.Equals(x.source.Analyzer, id)))
            {
                if (!source.Enabled || participant?.Settings is { Enabled: false })
                {
                    result.Add(Summarize(index, id, source.Path, source.Kind, 0, [], "disabled")
                        with { Fingerprint = SourceRun.FingerprintOf(source) });
                    continue;
                }
                var files = Paths.ExpandGlob(baseDir, Environment.ExpandEnvironmentVariables(source.Path))
                    .Where(f => !dotnet || File.Exists(f) && (C4GenEngine.IsProjectFile(f)
                        || f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                var selected = new HashSet<string>(PathsComparer);
                foreach (var file in files)
                {
                    inputs.Add(file);
                    if (dotnet)
                    {
                        if (diag.InputProjects.TryGetValue(file, out var projects)) selected.UnionWith(projects);
                    }
                    else
                    {
                        var prefix = Paths.WithTrailingSeparator(file);
                        foreach (var (key, unit) in units)
                        {
                            if (unit.Path.Length == 0) continue;
                            var full = Paths.Combine(root, unit.Path);
                            if (PathsComparer.Equals(file, full) || full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                                selected.Add(key);
                        }
                    }
                }
                claimed.UnionWith(selected);
                var error = files.Count == 0 ? "mask" : !dotnet && fragment is null ? "analyzer-error" : null;
                result.Add(Summarize(index, id, source.Path, source.Kind, files.Count, selected.Select(k => units[k]), error)
                    with { Fingerprint = SourceRun.FingerprintOf(source) });
            }

            if (participant?.Enabled != true) continue;
            var remaining = units.Where(x => !claimed.Contains(x.Key)).Select(x => x.Value).ToList();
            var extra = dotnet ? diag.InputProjects.Keys.Count(file => !inputs.Contains(file)) : 0;
            if (remaining.Count > 0 || extra > 0 || !config.SourcesOf(id).Any())
                result.Add(Summarize(-1, id, "По соглашениям", null, extra > 0 ? extra : remaining.Count,
                    remaining, !dotnet && fragment is null ? "analyzer-error" : null));
        }
        result.Sort((a, b) => a.Index == b.Index ? StringComparer.Ordinal.Compare(a.Analyzer, b.Analyzer)
            : (a.Index < 0 ? int.MaxValue : a.Index).CompareTo(b.Index < 0 ? int.MaxValue : b.Index));
    }

    private static SourceRun Summarize(int index, string id, string path, string? kind, int files,
        IEnumerable<SourceUnit> selected, string? nothing)
    {
        var rows = selected.OrderBy(u => u.Path, StringComparer.Ordinal).ThenBy(u => u.Name, StringComparer.Ordinal).ToList();
        var containers = rows.Where(u => u.Kind == "container").Select(u => u.Element).Distinct().Count();
        var excluded = rows.Count(u => u.Kind == "excluded");
        if (nothing is null && containers == 0)
            nothing = excluded > 0 && excluded == rows.Count ? "excluded" : "no-deployable";
        return new SourceRun(index, id, path, kind, files, rows.Count, containers,
            rows.Count(u => u.Kind == "library"), excluded, nothing, rows);
    }
}
