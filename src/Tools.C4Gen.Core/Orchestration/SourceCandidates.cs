using Tools.C4Gen.Config;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Orchestration;

/// <summary>Кандидат в реестр источников: что нашлось в папке профиля по заготовкам анализаторов.</summary>
/// <param name="Path">Путь для sources[].path — от папки c4gen.json, через «/».</param>
public sealed record SourceCandidate(string Analyzer, string AnalyzerName, SourcePreset Preset, string Path)
{
    public string Title => $"{AnalyzerName} · {Preset.Title} · {Path}";

    public SourceConfig ToSource() => new()
    {
        Analyzer = Analyzer,
        Kind = Preset.Id,
        Path = Path,
        Exclude = Preset.Exclude.ToList(),
    };
}

/// <summary>
/// Поиск кандидатов по заготовкам источников из манифестов (sources[].find): обход папки профиля без node_modules,
/// bin, obj и скрытых папок, не глубже <see cref="MaxDepth"/>. Уже записанные в реестр пути пропускаются.
/// </summary>
public static class SourceCandidates
{
    public const int MaxDepth = 6;

    public static List<SourceCandidate> Find(IEnumerable<AnalyzerManifest> manifests, string rootDir, string configDir,
        IEnumerable<SourceConfig>? existing = null, int limit = 200)
    {
        var result = new List<SourceCandidate>();
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return result;
        var presets = manifests.SelectMany(m => m.Sources.Where(p => p.Find.Count > 0).Select(p => (Manifest: m, Preset: p))).ToList();
        if (presets.Count == 0) return result;
        var taken = (existing ?? Enumerable.Empty<SourceConfig>()).Select(s => (s.Analyzer.ToLowerInvariant(), s.Path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant())).ToHashSet();
        var seen = new HashSet<(string, string)>();
        var root = System.IO.Path.GetFullPath(rootDir);
        var baseDir = string.IsNullOrWhiteSpace(configDir) ? root : System.IO.Path.GetFullPath(configDir);

        void Walk(string dir, int depth)
        {
            if (result.Count >= limit) return;
            IEnumerable<string> files;
            try { files = Directory.GetFiles(dir).Order(StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            foreach (var file in files)
            {
                var relative = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
                foreach (var (manifest, preset) in presets)
                {
                    if (!preset.Find.Any(mask => RuleGlob.IsMatch(relative, mask))) continue;
                    var target = preset.Target == "folder" ? System.IO.Path.GetDirectoryName(file)! : file;
                    var path = System.IO.Path.GetRelativePath(baseDir, target).Replace('\\', '/');
                    if (path == ".") path = "";
                    var key = (manifest.Id.ToLowerInvariant(), path.TrimEnd('/').ToLowerInvariant());
                    if (path.Length == 0 || taken.Contains(key) || !seen.Add(key)) continue;
                    result.Add(new SourceCandidate(manifest.Id, manifest.Name, preset, path));
                    if (result.Count >= limit) return;
                }
            }
            if (depth <= 0) return;
            string[] dirs;
            try { dirs = Directory.GetDirectories(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            foreach (var sub in dirs.Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = System.IO.Path.GetFileName(sub);
                if (name.StartsWith('.') || AnalyzerDiscovery.SkipDirs.Contains(name)) continue;
                Walk(sub, depth - 1);
            }
        }

        Walk(root, MaxDepth);
        return result;
    }
}
