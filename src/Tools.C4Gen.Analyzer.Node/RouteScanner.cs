using System.Text.RegularExpressions;

namespace Tools.C4Gen.Analyzer.Node;

/// <param name="Method">GET, POST… или * (all).</param>
/// <param name="Path">Путь с префиксами монтирования: /api/users/:id.</param>
internal sealed record ServerRoute(string Method, string Path, string File, int Line, string What);

/// <summary>Исходник сервиса: путь относительно корня профиля, полный путь и текст без комментариев.</summary>
internal sealed record SourceText(string File, string FullPath, JsText Js);

/// <summary>
/// Маршруты Node-сервиса — то, что он предоставляет (provides http.route):
/// <list type="bullet">
/// <item>Express, Koa-router, Fastify, Hono: app/router/server/fastify.get('/x', …), router.route({ method, url }); маршрутизаторы —
/// переменные из express(), Router(), fastify(), new Hono()…;</item>
/// <item>префиксы: app.use('/api', router), app.register(plugin, { prefix }), app.route('/users', users) — и для маршрутизатора
/// из того же файла, и для импортированного модуля (import/require относительным путём), цепочкой;</item>
/// <item>NestJS: @Controller('users') + @Get(':id'), app.setGlobalPrefix('api').</item>
/// </list>
/// Без исполнения кода: маршруты из переменных и циклов не видны.
/// </summary>
internal static partial class RouteScanner
{
    /// <summary>Имена, которые и без объявления считаются маршрутизаторами (параметр плагина fastify, app из фабрики).</summary>
    private static readonly HashSet<string> DefaultRouters = new(StringComparer.Ordinal) { "app", "router", "server", "fastify", "routes", "route", "r" };

    /// <summary>Переменные-маршрутизаторы файла: const api = express.Router(), const app = fastify(), new Hono()…</summary>
    public static HashSet<string> Routers(string text) =>
        RouterDeclaration().Matches(text).Select(m => m.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);

    private sealed class Source
    {
        public required SourceText Text { get; init; }
        public HashSet<string> Routers { get; } = new(DefaultRouters, StringComparer.Ordinal);
        /// <summary>Имя → полный путь импортированного модуля.</summary>
        public Dictionary<string, string> Imports { get; } = new(StringComparer.Ordinal);
        public List<(string Receiver, string Method, string Path, int Line)> Routes { get; } = [];
        /// <summary>receiver.use(prefix, target): target — маршрутизатор этого файла или импорт.</summary>
        public List<(string Receiver, string Prefix, string Target)> Mounts { get; } = [];
    }

    public static List<ServerRoute> Scan(IReadOnlyList<SourceText> files)
    {
        var sources = files.Select(Parse).ToList();
        var byPath = sources.GroupBy(s => s.Text.FullPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var result = new List<ServerRoute>();

        // ---- Express и родственники
        foreach (var source in sources)
        foreach (var (receiver, method, path, line) in source.Routes)
        {
            var full = Join(PrefixOf(source, receiver, sources, byPath, 0), path);
            result.Add(new ServerRoute(method, full, source.Text.File, line, $"{receiver}.{method.ToLowerInvariant()}('{path}')"));
        }

        // ---- NestJS
        var globalPrefix = sources.Select(s => GlobalPrefix().Match(s.Text.Js.Text)).FirstOrDefault(m => m.Success)?.Groups["p"].Value ?? "";
        foreach (var source in sources)
        {
            var text = source.Text.Js.Text;
            var controllers = Controller().Matches(text).Select(m => (m.Index, Path: m.Groups["p"].Success ? m.Groups["p"].Value : m.Groups["p2"].Value)).ToList();
            if (controllers.Count == 0) continue;
            foreach (Match handler in Handler().Matches(text))
            {
                var owner = controllers.LastOrDefault(c => c.Index < handler.Index);
                if (owner.Path is null) continue;
                var method = handler.Groups["m"].Value.ToUpperInvariant();
                var path = handler.Groups["p"].Success ? handler.Groups["p"].Value : "";
                result.Add(new ServerRoute(method == "ALL" ? "*" : method, Join(globalPrefix, owner.Path, path), source.Text.File,
                    source.Text.Js.LineOf(handler.Index), $"@{handler.Groups["m"].Value}('{path}') в @Controller('{owner.Path}')"));
            }
        }
        return result;
    }

    private static Source Parse(SourceText file)
    {
        var source = new Source { Text = file };
        var js = file.Js;
        var text = js.Text;
        source.Routers.UnionWith(Routers(text));

        foreach (Match m in DefaultImport().Matches(text)) source.Imports[m.Groups["n"].Value] = Resolve(file.FullPath, m.Groups["f"].Value);
        foreach (Match m in NamedImport().Matches(text))
        foreach (var item in m.Groups["list"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = item.Split(" as ", StringSplitOptions.TrimEntries);
            var name = parts[^1].Trim();
            if (name.Length > 0) source.Imports[name] = Resolve(file.FullPath, m.Groups["f"].Value);
        }
        foreach (Match m in RequireImport().Matches(text)) source.Imports[m.Groups["n"].Value] = Resolve(file.FullPath, m.Groups["f"].Value);

        foreach (Match m in RouteCall().Matches(text))
        {
            var receiver = m.Groups["recv"].Value;
            if (!source.Routers.Contains(receiver)) continue;
            var method = m.Groups["m"].Value.ToUpperInvariant();
            method = method switch { "ALL" => "*", "DEL" => "DELETE", _ => method };
            source.Routes.Add((receiver, method, m.Groups["p"].Value, js.LineOf(m.Index)));
        }
        foreach (Match m in RouteObject().Matches(text))
        {
            var receiver = m.Groups["recv"].Value;
            if (!source.Routers.Contains(receiver)) continue;
            var open = m.Index + m.Length - 1;
            var close = js.MatchingClose(open);
            if (close < 0) continue;
            var url = ObjectUrl().Match(text, open, close - open);
            if (!url.Success) continue;
            var method = ObjectMethod().Match(text, open, close - open);
            source.Routes.Add((receiver, method.Success ? method.Groups["m"].Value.ToUpperInvariant() : "*", url.Groups["p"].Value, js.LineOf(m.Index)));
        }

        foreach (Match m in UseMount().Matches(text))
            source.Mounts.Add((m.Groups["recv"].Value, m.Groups["p"].Value, m.Groups["target"].Value));
        foreach (Match m in RegisterMount().Matches(text))
            source.Mounts.Add((m.Groups["recv"].Value, m.Groups["p"].Value, m.Groups["target"].Value));
        return source;
    }

    /// <summary>
    /// Префикс маршрутов receiver в файле: маршрутизатор смонтирован в этом же файле (app.use('/api', api)) — его префикс
    /// плюс префикс того, куда смонтировали; иначе файл импортирован и смонтирован в другом файле.
    /// </summary>
    private static string PrefixOf(Source source, string receiver, List<Source> all, Dictionary<string, Source> byPath, int depth)
    {
        if (depth > 6) return "";
        foreach (var (parent, prefix, target) in source.Mounts)
            if (target == receiver && !source.Imports.ContainsKey(target) && parent != receiver)
                return Join(PrefixOf(source, parent, all, byPath, depth + 1), prefix);
        foreach (var other in all)
        {
            if (other == source) continue;
            foreach (var (parent, prefix, target) in other.Mounts)
                if (other.Imports.TryGetValue(target, out var imported) && string.Equals(imported, source.Text.FullPath, StringComparison.OrdinalIgnoreCase))
                    return Join(PrefixOf(other, parent, all, byPath, depth + 1), prefix);
        }
        return "";
    }

    /// <summary>Сегменты путей через /: Join("api", "/users/", ":id") → /api/users/:id.</summary>
    internal static string Join(params string[] parts)
    {
        var segments = parts.SelectMany(p => (p ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries)).ToList();
        return "/" + string.Join('/', segments);
    }

    /// <summary>Относительный импорт → файл: ./routes/users → users.ts, users.js, users/index.ts…; «.js» в TS-импорте → .ts.</summary>
    private static string Resolve(string fromFile, string spec)
    {
        var basePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(fromFile)!, spec.Replace('/', Path.DirectorySeparatorChar)));
        var candidates = new List<string> { basePath };
        foreach (var extension in new[] { ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".mts", ".cts" }) candidates.Add(basePath + extension);
        if (Path.GetExtension(basePath) is ".js" or ".mjs" or ".cjs")
        {
            var stem = basePath[..^Path.GetExtension(basePath).Length];
            candidates.Add(stem + ".ts");
            candidates.Add(stem + ".mts");
            candidates.Add(stem + ".cts");
        }
        candidates.Add(Path.Combine(basePath, "index.ts"));
        candidates.Add(Path.Combine(basePath, "index.js"));
        return candidates.FirstOrDefault(c => File.Exists(c)) ?? basePath;
    }

    [GeneratedRegex(@"(?:const|let|var)\s+(?<name>[A-Za-z_$][\w$]*)\s*(?::\s*[\w.<>, ]+)?=\s*(?:await\s+)?(?:new\s+)?(?:express\s*\.\s*Router|Router|express|fastify|Fastify|Hono|OpenAPIHono|Koa|KoaRouter|createRouter|Elysia|restify\s*\.\s*createServer)\s*\(")]
    private static partial Regex RouterDeclaration();

    [GeneratedRegex(@"(?<![\w$.])(?<recv>[A-Za-z_$][\w$]*)\s*\.\s*(?<m>get|post|put|patch|delete|del|all|head|options)\s*(?:<[^<>()]*>)?\s*\(\s*(?<q>['""`])(?<p>/[^'""`\r\n]*)\k<q>")]
    private static partial Regex RouteCall();

    [GeneratedRegex(@"(?<![\w$.])(?<recv>[A-Za-z_$][\w$]*)\s*\.\s*route\s*\(\s*\{")]
    private static partial Regex RouteObject();

    [GeneratedRegex(@"\b(?:url|path)\s*:\s*(?<q>['""`])(?<p>/[^'""`]*)\k<q>")]
    private static partial Regex ObjectUrl();

    [GeneratedRegex(@"\bmethod\s*:\s*(?:\[\s*)?(?<q>['""])(?<m>[A-Za-z]+)\k<q>")]
    private static partial Regex ObjectMethod();

    // app.use('/api', auth, router) / router.use('/x', sub.routes()) / app.route('/users', users)
    [GeneratedRegex(@"(?<![\w$.])(?<recv>[A-Za-z_$][\w$]*)\s*\.\s*(?:use|route)\s*\(\s*(?<q>['""`])(?<p>/[^'""`]*)\k<q>\s*,\s*(?:[A-Za-z_$][\w$.()]*\s*,\s*)*?(?<target>[A-Za-z_$][\w$]*)\s*(?:\.\s*routes\s*\(\s*\))?\s*\)")]
    private static partial Regex UseMount();

    // fastify.register(plugin, { prefix: '/users' })
    [GeneratedRegex(@"(?<![\w$.])(?<recv>[A-Za-z_$][\w$]*)\s*\.\s*register\s*\(\s*(?<target>[A-Za-z_$][\w$]*)\s*,\s*\{[^{}]*?\bprefix\s*:\s*(?<q>['""`])(?<p>/[^'""`]*)\k<q>")]
    private static partial Regex RegisterMount();

    [GeneratedRegex(@"import\s+(?<n>[A-Za-z_$][\w$]*)\s*(?:,\s*\{[^}]*\})?\s+from\s+(?<q>['""])(?<f>\.{1,2}/[^'""]+)\k<q>")]
    private static partial Regex DefaultImport();

    [GeneratedRegex(@"import\s*(?:[A-Za-z_$][\w$]*\s*,\s*)?\{(?<list>[^}]*)\}\s*from\s*(?<q>['""])(?<f>\.{1,2}/[^'""]+)\k<q>")]
    private static partial Regex NamedImport();

    [GeneratedRegex(@"(?:const|let|var)\s+(?<n>[A-Za-z_$][\w$]*)\s*=\s*require\s*\(\s*(?<q>['""])(?<f>\.{1,2}/[^'""]+)\k<q>\s*\)")]
    private static partial Regex RequireImport();

    [GeneratedRegex(@"@Controller\s*\(\s*(?:(?<q>['""`])(?<p>[^'""`]*)\k<q>|\{[^{}]*?\bpath\s*:\s*(?<q2>['""`])(?<p2>[^'""`]*)\k<q2>[^{}]*\})?\s*\)")]
    private static partial Regex Controller();

    [GeneratedRegex(@"@(?<m>Get|Post|Put|Patch|Delete|All|Head|Options)\s*\(\s*(?:(?<q>['""`])(?<p>[^'""`]*)\k<q>)?\s*\)")]
    private static partial Regex Handler();

    [GeneratedRegex(@"setGlobalPrefix\s*\(\s*(?<q>['""`])(?<p>[^'""`]*)\k<q>")]
    private static partial Regex GlobalPrefix();
}
