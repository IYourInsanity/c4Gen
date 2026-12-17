using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Tools.C4Gen.Analyzer.Node;

/// <summary>Вид пакета: что из него получится на схеме.</summary>
internal static class PackageKinds
{
    /// <summary>Веб-приложение в браузере (React, Vue, Angular, Svelte…).</summary>
    public const string Spa = "spa";
    /// <summary>Веб-приложение с серверным рендерингом (Next.js, Nuxt, Remix, SvelteKit, Astro).</summary>
    public const string Ssr = "ssr";
    /// <summary>Мобильное приложение (React Native, Expo).</summary>
    public const string Mobile = "mobile";
    /// <summary>Node-сервис (Express, Fastify, NestJS, Koa, Hono…).</summary>
    public const string Service = "node-service";
    /// <summary>Библиотека (пакет рабочей области, UI-кит) — единица без элемента.</summary>
    public const string Library = "library";
    /// <summary>Корень рабочей области (workspaces) — только группа.</summary>
    public const string Workspace = "workspace";
    /// <summary>Инструменты, e2e, конфиги — единица без элемента.</summary>
    public const string Tool = "tool";
    /// <summary>Тема Keycloak (keycloakify) — часть IdP, не приложение.</summary>
    public const string KeycloakTheme = "keycloak-theme";

    public static bool IsApp(string kind) => kind is Spa or Ssr or Mobile or Service;
    public static bool IsFrontend(string kind) => kind is Spa or Ssr or Mobile;
}

/// <summary>package.json и то, что о нём известно.</summary>
internal sealed class NodePackage
{
    public required string Dir { get; init; }
    /// <summary>Папка относительно корня профиля, через /; корень — «.».</summary>
    public required string RelativeDir { get; init; }
    public required string ManifestText { get; init; }
    public string Name { get; set; } = "";
    public string Folder => Path.GetFileName(Path.TrimEndingDirectorySeparator(Dir));
    public string? Version { get; set; }
    public string? Description { get; set; }
    public bool HasEntryPoints { get; set; }
    public Dictionary<string, string> Dependencies { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> DevDependencies { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> PeerDependencies { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Scripts { get; } = new(StringComparer.Ordinal);
    /// <summary>Маски пакетов рабочей области (workspaces, pnpm-workspace.yaml); пусто — не корень.</summary>
    public List<string> Workspaces { get; } = [];
    /// <summary>Солюшены .NET, где этот фронт подключён как .esproj — по ним systems[].solutions.</summary>
    public SortedSet<string> Solutions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public NodePackage? WorkspaceRoot { get; set; }
    public string Kind { get; set; } = PackageKinds.Tool;
    /// <summary>Технологии для подписи: React, Vite, TypeScript.</summary>
    public List<string> Technologies { get; } = [];

    public string ManifestPath => RelativeDir == "." ? "package.json" : RelativeDir + "/package.json";
    public bool IsWorkspaceRoot => Workspaces.Count > 0;

    public bool Has(string dependency) =>
        Dependencies.ContainsKey(dependency) || DevDependencies.ContainsKey(dependency) || PeerDependencies.ContainsKey(dependency);

    public bool HasRuntime(string dependency) => Dependencies.ContainsKey(dependency);

    public bool HasAny(IEnumerable<string> dependencies) => dependencies.Any(d => Has(d));

    /// <summary>Строка package.json, где упомянут ключ (для доказательств).</summary>
    public int LineOf(string key)
    {
        var index = ManifestText.IndexOf($"\"{key}\"", StringComparison.Ordinal);
        return index < 0 ? 0 : 1 + ManifestText.AsSpan(0, index).Count('\n');
    }

    /// <summary>Группа для размещения: солюшен с .esproj, иначе рабочая область.</summary>
    public string? Group => Solutions.FirstOrDefault() ?? WorkspaceRoot?.Name;

    public List<string> Groups()
    {
        var groups = Solutions.ToList();
        if (WorkspaceRoot is not null) groups.Add(WorkspaceRoot.Name);
        return groups;
    }
}

/// <summary>
/// Поиск и разбор package.json: рабочие области (workspaces, pnpm-workspace.yaml), .esproj в солюшенах, вид пакета по зависимостям.
/// </summary>
internal static partial class PackageScanner
{
    /// <summary>Папки, куда не спускаемся: зависимости, сборка, кэши инструментов.</summary>
    public static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".hg", ".svn", ".vs", ".idea", ".vscode", "bin", "obj", "dist", "build", "out", ".next", ".nuxt",
        ".svelte-kit", ".output", ".turbo", ".cache", ".parcel-cache", ".angular", "coverage", "storybook-static", ".c4gen",
        ".yarn", ".pnpm-store", "bower_components", "jspm_packages", "packages-cache",
    };

    public const int MaxDepth = 8;

    // ---- признаки видов: порядок — приоритет подписи
    private static readonly (string Package, string Title)[] SsrFrameworks =
        [("next", "Next.js"), ("nuxt", "Nuxt"), ("@remix-run/react", "Remix"), ("@remix-run/node", "Remix"), ("@sveltejs/kit", "SvelteKit"), ("astro", "Astro"), ("@analogjs/platform", "Analog")];
    private static readonly (string Package, string Title)[] MobileFrameworks =
        [("expo", "Expo"), ("react-native", "React Native")];
    private static readonly (string Package, string Title)[] UiFrameworks =
        [("react", "React"), ("react-dom", "React"), ("vue", "Vue"), ("@angular/core", "Angular"), ("svelte", "Svelte"), ("solid-js", "SolidJS"), ("preact", "Preact"), ("lit", "Lit")];
    private static readonly (string Package, string Title)[] ServerFrameworks =
        [("@nestjs/core", "NestJS"), ("express", "Express"), ("fastify", "Fastify"), ("koa", "Koa"), ("hono", "Hono"), ("@hapi/hapi", "hapi"),
         ("restify", "Restify"), ("@apollo/server", "Apollo Server"), ("apollo-server", "Apollo Server"), ("graphql-yoga", "GraphQL Yoga"), ("elysia", "Elysia")];
    private static readonly (string Package, string Title)[] Bundlers =
        [("vite", "Vite"), ("react-scripts", "CRA"), ("@angular/cli", "Angular CLI"), ("@angular-devkit/build-angular", "Angular CLI"), ("@vue/cli-service", "Vue CLI"),
         ("webpack", "webpack"), ("@rsbuild/core", "Rsbuild"), ("@rspack/core", "Rspack"), ("parcel", "Parcel"), ("esbuild", "esbuild"), ("@nx/vite", "Vite")];

    public static IEnumerable<string> FrontendMarkers => SsrFrameworks.Concat(MobileFrameworks).Concat(UiFrameworks).Select(f => f.Package);

    /// <summary>Все package.json под корнями поиска (без node_modules и папок сборки), по пути.</summary>
    public static List<NodePackage> Discover(string root, IReadOnlyList<string> searchRoots, IReadOnlyList<string> exclude, List<string> warnings, CancellationToken ct, Action<string, string>? excluded = null)
    {
        var found = new SortedDictionary<string, NodePackage>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in searchRoots)
        foreach (var file in Walk(dir, 0, ct))
        {
            if (found.ContainsKey(file)) continue;
            var packageDir = Path.GetDirectoryName(file)!;
            var relative = Relative(root, packageDir);
            if (exclude.Count > 0 && PathGlob.Any(relative, exclude))
            {
                excluded?.Invoke(Relative(root, file), relative);
                continue;
            }
            if (Read(file, relative, warnings) is { } package)
            {
                if (exclude.Count > 0 && PathGlob.Any(package.Name, exclude))
                {
                    excluded?.Invoke(Relative(root, file), package.Name);
                    continue;
                }
                found[file] = package;
            }
        }
        var packages = found.Values.ToList();
        LinkWorkspaces(root, packages);
        LinkSolutions(root, packages, warnings);
        foreach (var package in packages) Classify(package);
        return packages;
    }

    public static string Relative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        return relative.Length == 0 ? "." : relative;
    }

    private static IEnumerable<string> Walk(string dir, int depth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > MaxDepth || !Directory.Exists(dir)) yield break;
        var manifest = Path.Combine(dir, "package.json");
        if (File.Exists(manifest)) yield return Path.GetFullPath(manifest);

        List<string> subdirs;
        try
        {
            subdirs = Directory.GetDirectories(dir).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var sub in subdirs)
        {
            var name = Path.GetFileName(sub);
            if (SkipDirs.Contains(name) || name.StartsWith('.')) continue;
            foreach (var file in Walk(sub, depth + 1, ct)) yield return file;
        }
    }

    private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    internal static NodePackage? Read(string file, string relativeDir, List<string> warnings)
    {
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (IOException ex)
        {
            warnings.Add($"{relativeDir}/package.json не читается: {ex.Message}");
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(text, JsonOptions);
            var rootElement = doc.RootElement;
            if (rootElement.ValueKind != JsonValueKind.Object) return null;
            var dir = Path.GetDirectoryName(file)!;
            var package = new NodePackage { Dir = dir, RelativeDir = relativeDir, ManifestText = text };
            package.Name = Str(rootElement, "name") is { Length: > 0 } name ? name : package.Folder;
            package.Version = Str(rootElement, "version");
            package.Description = Str(rootElement, "description");
            package.HasEntryPoints = rootElement.TryGetProperty("main", out _) || rootElement.TryGetProperty("module", out _)
                                     || rootElement.TryGetProperty("exports", out _) || rootElement.TryGetProperty("types", out _);
            Map(rootElement, "dependencies", package.Dependencies);
            Map(rootElement, "devDependencies", package.DevDependencies);
            Map(rootElement, "peerDependencies", package.PeerDependencies);
            Map(rootElement, "scripts", package.Scripts);
            if (rootElement.TryGetProperty("workspaces", out var workspaces))
            {
                var list = workspaces.ValueKind == JsonValueKind.Object && workspaces.TryGetProperty("packages", out var nested) ? nested : workspaces;
                if (list.ValueKind == JsonValueKind.Array)
                    package.Workspaces.AddRange(list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
            }
            var pnpm = Path.Combine(dir, "pnpm-workspace.yaml");
            if (File.Exists(pnpm)) package.Workspaces.AddRange(PnpmWorkspaces(File.ReadAllText(pnpm)));
            return package;
        }
        catch (JsonException ex)
        {
            warnings.Add($"{relativeDir}/package.json — не JSON: {ex.Message}");
            return null;
        }
    }

    private static string? Str(JsonElement e, string property) =>
        e.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void Map(JsonElement e, string property, Dictionary<string, string> target)
    {
        if (!e.TryGetProperty(property, out var section) || section.ValueKind != JsonValueKind.Object) return;
        foreach (var item in section.EnumerateObject())
            target[item.Name] = item.Value.ValueKind == JsonValueKind.String ? item.Value.GetString() ?? "" : item.Value.ToString();
    }

    /// <summary>packages: из pnpm-workspace.yaml («- 'apps/*'»), исключения «!…» пропускаются.</summary>
    internal static IEnumerable<string> PnpmWorkspaces(string yaml)
    {
        var inPackages = false;
        foreach (var raw in yaml.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.TrimStart().StartsWith('#')) continue;
            if (!char.IsWhiteSpace(line[0]) && !line.StartsWith('-'))
            {
                inPackages = line.StartsWith("packages:", StringComparison.Ordinal);
                continue;
            }
            if (!inPackages) continue;
            var item = line.Trim();
            if (!item.StartsWith('-')) continue;
            var value = item[1..].Trim().Trim('\'', '"');
            if (value.Length > 0 && !value.StartsWith('!')) yield return value;
        }
    }

    /// <summary>Пакет → ближайший корень рабочей области выше по дереву, чьи маски его включают.</summary>
    private static void LinkWorkspaces(string root, List<NodePackage> packages)
    {
        var roots = packages.Where(p => p.IsWorkspaceRoot).OrderByDescending(p => p.Dir.Length).ToList();
        foreach (var package in packages.Where(p => !p.IsWorkspaceRoot))
        {
            foreach (var candidate in roots)
            {
                if (!package.Dir.StartsWith(candidate.Dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                var inner = Relative(candidate.Dir, package.Dir);
                if (candidate.Workspaces.Any(w => PathGlob.IsMatch(inner, w.TrimEnd('/'))))
                {
                    package.WorkspaceRoot = candidate;
                    break;
                }
            }
        }
    }

    /// <summary>.esproj в солюшенах (корень и два уровня ниже): фронт в солюшене .NET размещается по systems[].solutions.</summary>
    private static void LinkSolutions(string root, List<NodePackage> packages, List<string> warnings)
    {
        var byDir = packages.ToDictionary(p => Path.TrimEndingDirectorySeparator(p.Dir), StringComparer.OrdinalIgnoreCase);
        foreach (var solution in Solutions(root, 0))
        {
            IEnumerable<string> projects;
            try
            {
                projects = solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                    ? XDocument.Load(solution).Descendants().Where(e => e.Name.LocalName == "Project")
                        .Select(e => (string?)e.Attribute("Path")).OfType<string>().ToList()
                    : SlnProject().Matches(File.ReadAllText(solution)).Select(m => m.Groups["path"].Value).ToList();
            }
            catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
            {
                warnings.Add($"{Relative(root, solution)} не читается: {ex.Message}");
                continue;
            }
            var solutionDir = Path.GetDirectoryName(solution)!;
            foreach (var esproj in projects.Where(p => p.EndsWith(".esproj", StringComparison.OrdinalIgnoreCase)))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(solutionDir, esproj.Replace('\\', Path.DirectorySeparatorChar))))!;
                if (byDir.TryGetValue(Path.TrimEndingDirectorySeparator(dir), out var package))
                    package.Solutions.Add(Path.GetFileNameWithoutExtension(solution));
            }
        }
    }

    private static IEnumerable<string> Solutions(string dir, int depth)
    {
        if (depth > 2 || !Directory.Exists(dir)) yield break;
        string[] files;
        string[] subdirs;
        try
        {
            files = Directory.GetFiles(dir);
            subdirs = Directory.GetDirectories(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var file in files.Order(StringComparer.OrdinalIgnoreCase))
            if (file.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                yield return file;
        foreach (var sub in subdirs.Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(sub);
            if (SkipDirs.Contains(name) || name.StartsWith('.')) continue;
            foreach (var file in Solutions(sub, depth + 1)) yield return file;
        }
    }

    /// <summary>
    /// Вид пакета. SSR и мобильные — по фреймворку; сервис — серверный фреймворк в dependencies без фреймворка UI;
    /// SPA — UI-фреймворк в dependencies (или с бандлером/скриптом запуска), а не только в peerDependencies;
    /// пакет с main/exports без бандлера — библиотека.
    /// </summary>
    internal static void Classify(NodePackage p)
    {
        p.Technologies.Clear();
        var bundler = Bundlers.FirstOrDefault(b => p.Has(b.Package)).Title;
        var typescript = p.Has("typescript");
        var runsApp = p.Scripts.Keys.Any(k => k is "start" or "dev" or "serve" or "preview") || File.Exists(Path.Combine(p.Dir, "index.html"))
                      || File.Exists(Path.Combine(p.Dir, "public", "index.html"));

        if (p.Has("keycloakify"))
        {
            p.Kind = PackageKinds.KeycloakTheme;
            return;
        }
        var ssr = SsrFrameworks.FirstOrDefault(f => p.Has(f.Package)).Title;
        var mobile = MobileFrameworks.FirstOrDefault(f => p.Has(f.Package)).Title;
        var ui = UiFrameworks.FirstOrDefault(f => p.HasRuntime(f.Package)).Title
                 ?? (bundler is not null || runsApp ? UiFrameworks.FirstOrDefault(f => p.DevDependencies.ContainsKey(f.Package)).Title : null);
        var server = ServerFrameworks.FirstOrDefault(f => p.HasRuntime(f.Package)).Title;

        if (ssr is not null)
        {
            p.Kind = PackageKinds.Ssr;
            p.Technologies.Add(ssr);
            if (UiFrameworks.FirstOrDefault(f => p.Has(f.Package)).Title is { } inner && inner != ssr) p.Technologies.Add(inner);
        }
        else if (mobile is not null)
        {
            p.Kind = PackageKinds.Mobile;
            p.Technologies.Add(mobile);
        }
        else if (server is not null && (ui is null || bundler is null))
        {
            p.Kind = PackageKinds.Service;
            p.Technologies.Add("Node.js");
            p.Technologies.Add(server);
        }
        else if (ui is not null && !(p.HasEntryPoints && bundler is null && !runsApp))
        {
            p.Kind = PackageKinds.Spa;
            p.Technologies.Add(ui);
            if (bundler is not null) p.Technologies.Add(bundler);
        }
        else if (p.IsWorkspaceRoot) p.Kind = PackageKinds.Workspace;
        else if (p.HasEntryPoints || p.WorkspaceRoot is not null || UiFrameworks.Any(f => p.PeerDependencies.ContainsKey(f.Package))) p.Kind = PackageKinds.Library;
        else p.Kind = PackageKinds.Tool;

        if (typescript && PackageKinds.IsApp(p.Kind)) p.Technologies.Add("TypeScript");
    }

    [GeneratedRegex(@"^Project\(""\{[^}]+\}""\)\s*=\s*""[^""]*""\s*,\s*""(?<path>[^""]*)""", RegexOptions.Multiline)]
    private static partial Regex SlnProject();
}
