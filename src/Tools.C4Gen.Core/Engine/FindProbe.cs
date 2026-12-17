using System.Text.Json;
using System.Text.RegularExpressions;
using Tools.C4Gen.Analysis;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Engine;

/// <summary>Место совпадения способа: проект, где оно, куда смотреть («файл:строка» или «файл») и что совпало.</summary>
public sealed record ProbeMatch(string Project, string Where, string Text);

/// <summary>
/// Ответ «Проверить способы» по одному способу записи: номер в <c>find</c>, что нашлось (Hit — есть совпадения, Miss — нет,
/// Unknown — без генерации не проверить), фраза для людей и сами места.
/// </summary>
public sealed record FindProbeResult(int Index, FindHitState State, string Text, IReadOnlyList<ProbeMatch> Matches);

/// <summary>
/// «Проверить способы» (0.7.30, макет 18): быстрый проход по файлам для способов одной записи реестра, без генерации — без
/// Roslyn, MSBuild и кэша. Способ «проект» — по имени файла проекта и папке фронта, «пакет» — по PackageReference в *.csproj и
/// зависимостям package.json, «код» — по тексту *.cs (те же маски, что у разбора: <c>CodeSnippets</c>), «секция» — по конфигам
/// с теми же масками файлов, что у разбора, и тем же правилом совпадения (<c>AppSettingsScanner.SectionMatches</c>).
/// Чего без генерации не узнать (id и fqn элементов, единицы анализаторов, «в глубине» через ссылки между проектами), в ответе
/// сказано словами: проход ищет везде в папке профиля, а не только в проекте сервиса. Значения секретных путей маскируются.
/// </summary>
public static class FindProbe
{
    /// <summary>Сколько совпадений собирается на способ: дальше проход бессмысленно продолжать.</summary>
    public const int MaxMatches = 200;

    private const long MaxFileBytes = 2_000_000;

    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".git", "bin", "obj", ".vs", ".idea", ".c4gen", ".vscode" };

    private static readonly Regex PackageReference = new(@"<PackageReference\s[^>]*?(?:Include|Update)\s*=\s*""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private sealed record Tree(IReadOnlyList<string> Projects, IReadOnlyList<string> Frontends, IReadOnlyList<string> CodeFiles);

    /// <summary>Способы записи реестра; результат — по одному на каждый способ, в порядке <c>find</c>.</summary>
    public static IReadOnlyList<FindProbeResult> Run(ElementEntry entry, string rootDir, C4GenConfig config, CancellationToken ct = default) =>
        RunFinds(entry.Find, rootDir, config, ct);

    /// <summary>То же для списка способов (запись ещё не сохранена).</summary>
    public static IReadOnlyList<FindProbeResult> RunFinds(IReadOnlyList<ResourceFind> finds, string rootDir, C4GenConfig config, CancellationToken ct = default)
    {
        var results = new List<FindProbeResult>();
        Tree? tree = null;
        Tree Files() => tree ??= Walk(rootDir, ct);

        for (var i = 0; i < finds.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var find = finds[i];
            if (find is null || find.IsEmpty)
            {
                results.Add(new FindProbeResult(i, FindHitState.Unknown, "способ пустой — искать нечего", []));
                continue;
            }
            if (!Directory.Exists(rootDir))
            {
                results.Add(new FindProbeResult(i, FindHitState.Unknown, "папка профиля не найдена", []));
                continue;
            }
            results.Add(find.By switch
            {
                ResourceFind.Project => ProbeProject(i, find, Files(), rootDir),
                ResourceFind.Package => ProbePackage(i, find, Files(), rootDir, ct),
                ResourceFind.Code => ProbeCode(i, find, Files(), rootDir, ct),
                ResourceFind.Section => ProbeSection(i, find, Files(), rootDir, config, ct),
                _ => new FindProbeResult(i, FindHitState.Unknown, "такой способ проход не проверяет", []),
            });
        }
        return results;
    }

    // ------------------------------------------------------------------ способы

    private static FindProbeResult ProbeProject(int index, ResourceFind find, Tree tree, string root)
    {
        var matches = new List<ProbeMatch>();
        foreach (var path in tree.Projects)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (Glob.IsMatch(name, find.Value)) matches.Add(new ProbeMatch(name, Relative(root, path), Relative(root, path)));
        }
        foreach (var dir in tree.Frontends)
        {
            var name = Path.GetFileName(dir);
            if (Glob.IsMatch(name, find.Value)) matches.Add(new ProbeMatch(name, Relative(root, dir), "папка фронта " + Relative(root, dir)));
        }
        if (matches.Count > 0) return Found(index, find, matches);
        return new FindProbeResult(index, FindHitState.Unknown,
            "по имени файла проекта и папке фронта не найден; id, единицу анализатора и fqn проверяет только генерация", []);
    }

    private static FindProbeResult ProbePackage(int index, ResourceFind find, Tree tree, string root, CancellationToken ct)
    {
        var matches = new List<ProbeMatch>();
        foreach (var path in tree.Projects)
        {
            ct.ThrowIfCancellationRequested();
            if (ReadText(path) is not { } text) continue;
            foreach (Match match in PackageReference.Matches(text))
            {
                var package = match.Groups[1].Value;
                if (!ResourceCatalog.PackageMatches(package, find.Value)) continue;
                matches.Add(new ProbeMatch(Path.GetFileNameWithoutExtension(path), Relative(root, path), package));
                if (matches.Count >= MaxMatches) return Found(index, find, matches);
            }
        }
        foreach (var dir in tree.Frontends)
        {
            ct.ThrowIfCancellationRequested();
            var file = Path.Combine(dir, "package.json");
            foreach (var package in NpmDependencies(file))
            {
                if (!ResourceCatalog.PackageMatches("npm:" + package, find.Value)) continue;
                matches.Add(new ProbeMatch(Path.GetFileName(dir), Relative(root, file), "npm:" + package));
            }
        }
        return matches.Count > 0 ? Found(index, find, matches) : Missed(index, "пакета нет ни в одном *.csproj и package.json");
    }

    private static FindProbeResult ProbeCode(int index, ResourceFind find, Tree tree, string root, CancellationToken ct)
    {
        var regex = CodeSnippets.RegexOf(find.Value);
        var projectDirs = tree.Projects.Select(p => Path.GetDirectoryName(p)).Where(d => d is not null).Select(d => d!)
            .OrderByDescending(d => d.Length).ToList();
        var matches = new List<ProbeMatch>();
        foreach (var file in tree.CodeFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (ReadText(file) is not { } text) continue;
            Match match;
            try
            {
                match = regex.Match(text);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }
            if (!match.Success) continue;
            var line = 1;
            for (var i = 0; i < match.Index; i++) if (text[i] == '\n') line++;
            var owner = projectDirs.FirstOrDefault(d => file.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            var name = owner is null ? "(вне проектов)" : Path.GetFileName(owner);
            matches.Add(new ProbeMatch(name, $"{Relative(root, file)}:{line}", $"{Relative(root, file)}:{line}"));
            if (matches.Count >= MaxMatches) break;
        }
        return matches.Count > 0 ? Found(index, find, matches) : Missed(index, "в *.cs фрагмент не встречается");
    }

    private static FindProbeResult ProbeSection(int index, ResourceFind find, Tree tree, string root, C4GenConfig config, CancellationToken ct)
    {
        var matches = new List<ProbeMatch>();
        foreach (var csproj in tree.Projects)
        {
            var project = new ProjectInfo { Name = Path.GetFileNameWithoutExtension(csproj), FullPath = csproj };
            foreach (var file in AppSettingsScanner.ConfigFiles(project, config.Scan.ConfigFiles))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > MaxFileBytes) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    foreach (var (path, leaf) in AppSettingsScanner.SectionMatches(doc.RootElement, find))
                    {
                        var shown = SecretPaths.Display(path, leaf);
                        matches.Add(new ProbeMatch(project.Name, Relative(root, file), shown is null ? path : $"{path} = {shown}"));
                        if (matches.Count >= MaxMatches) return Found(index, find, matches);
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    // битый конфиг — как при разборе: пропускается
                }
            }
        }
        return matches.Count > 0 ? Found(index, find, matches) : Missed(index, "в конфигах проектов путь и значение не встречаются");
    }

    // ------------------------------------------------------------------ ответ

    private static FindProbeResult Found(int index, ResourceFind find, List<ProbeMatch> matches)
    {
        var projects = matches.GroupBy(m => m.Project, StringComparer.OrdinalIgnoreCase).ToList();
        var shown = string.Join(", ", projects.Take(4).Select(g => $"{g.Key} ({g.First().Text})"));
        var more = projects.Count > 4 ? $" и ещё {projects.Count - 4}" : "";
        var tail = find.By is ResourceFind.Code or ResourceFind.Package && !find.Deep
            ? " Без «в глубине» разбор ищет только в проекте самого сервиса."
            : "";
        return new FindProbeResult(index, FindHitState.Hit, $"совпало: {ConfigKeyEntry.Plural(projects.Count)} — {shown}{more}.{tail}", matches);
    }

    private static FindProbeResult Missed(int index, string reason) => new(index, FindHitState.Miss, "не нашлось: " + reason, []);

    // ------------------------------------------------------------------ файлы

    /// <summary>Один проход по папке профиля: проекты, папки фронтов (где package.json), файлы кода. Служебные папки пропускаются.</summary>
    private static Tree Walk(string root, CancellationToken ct)
    {
        var projects = new List<string>();
        var frontends = new List<string>();
        var code = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                    if (!SkippedDirs.Contains(Path.GetFileName(sub))) pending.Push(sub);
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) projects.Add(file);
                    else if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) code.Add(file);
                    else if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase)) frontends.Add(dir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // недоступная папка пропускается
            }
        }
        return new Tree(projects.Order(StringComparer.Ordinal).ToList(), frontends.Order(StringComparer.Ordinal).ToList(),
            code.Order(StringComparer.Ordinal).ToList());
    }

    private static string? ReadText(string file)
    {
        try
        {
            return new FileInfo(file).Length > MaxFileBytes ? null : File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<string> NpmDependencies(string packageJson)
    {
        var names = new List<string>();
        try
        {
            if (!File.Exists(packageJson)) return names;
            using var doc = JsonDocument.Parse(File.ReadAllText(packageJson), new JsonDocumentOptions { AllowTrailingCommas = true });
            foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies" })
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object)
                    names.AddRange(deps.EnumerateObject().Select(p => p.Name));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // битый package.json — как при разборе
        }
        return names;
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
