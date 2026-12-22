using Tools.C4Gen.Util;
using System.Text;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Output;

public sealed record GeneratedFile(string RelativePath, string Content);

/// <summary>
/// Раскладывает модель по папкам (LikeC4 склеивает все .c4 рабочей папки в одну модель):
///
///   _spec/spec.c4                      виды элементов, теги
///   _landscape/                        системы, акторы, внешние системы, инфраструктура, общие либы, ландшафт
///   &lt;солюшен&gt;/1-context/views.c4        уровень 1 — система в окружении
///   &lt;солюшен&gt;/2-containers/model.c4     уровень 2 — контейнеры и БД (extend системы) + их связи
///   &lt;солюшен&gt;/2-containers/views.c4
///   &lt;солюшен&gt;/3-components/&lt;сервис&gt;.c4 уровень 3 — компоненты/слайсы (extend контейнера) + связи + view
///   manual/                            ручное, не перезаписывается
///
/// Каждая связь пишется в файл своего источника (если источник в ландшафте — в файл цели).
/// Сгенерированные файлы помечены заголовком; устаревшие удаляются при следующем запуске.
/// </summary>
public static class LikeC4Writer
{
    internal const string Marker = "// Сгенерировано c4gen";
    private const string LandscapeDir = "_landscape";

    private static readonly (string Kind, string[] Style)[] ElementKinds =
    [
        ("actor", new[] { "shape person" }),
        ("system", Array.Empty<string>()),
        ("external_system", new[] { "color muted" }),
        ("container", Array.Empty<string>()),
        ("component", Array.Empty<string>()),
        ("libraries", new[] { "color slate" }),
        ("library", new[] { "color slate" }),
        ("database", new[] { "shape storage" }),
        ("queue", new[] { "shape queue" }),
        ("cache", new[] { "shape storage", "color sky" }),
        ("storage", new[] { "shape storage" }),
        ("identity", new[] { "color indigo" }),
    ];

    private static readonly (string Kind, string[] Style)[] RelationshipKinds =
    [
        ("proxy", new[] { "color secondary", "line dotted", "head open" }),
        ("http", new[] { "color primary", "line solid" }),
        ("grpc", new[] { "color indigo", "line solid", "head diamond" }),
        ("async", new[] { "color amber", "line dashed" }),
        ("uses", new[] { "color gray", "line solid", "head vee" }),
        ("hosts", new[] { "color slate", "line dotted", "head odiamond" }),
    ];

    private static readonly HashSet<string> InfraKinds = new(StringComparer.Ordinal) { "database", "queue", "cache", "storage", "identity" };

    // ------------------------------------------------------------------ раскладка

    private sealed class Layout
    {
        public Dictionary<string, StringBuilder> ModelParts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, StringBuilder> ViewParts { get; } = new(StringComparer.Ordinal);
        public Dictionary<C4Element, string> ComponentFiles { get; } = new();

        public StringBuilder Model(string file) => Get(ModelParts, file);
        public StringBuilder Views(string file) => Get(ViewParts, file);

        private static StringBuilder Get(Dictionary<string, StringBuilder> map, string file)
        {
            if (!map.TryGetValue(file, out var sb)) map[file] = sb = new StringBuilder();
            return sb;
        }
    }

    public static IReadOnlyList<GeneratedFile> Render(C4Model model, C4GenConfig config, string landscapeName)
    {
        var layout = new Layout();
        var header = $"{Marker} ({landscapeName}). НЕ РЕДАКТИРУЙТЕ — файл перезаписывается.\n" +
                     "// Ручные дополнения — в manual/ (extend, акторы, свои view) или в c4gen.json.\n\n";

        AssignComponentFiles(model, layout);
        RenderLandscape(model, layout);
        RenderSolutions(model, layout);
        RenderRelations(model, layout);
        RenderViews(model, layout, config.Views);

        var files = new List<GeneratedFile> { new("_spec/spec.c4", header + RenderSpec(model, config)) };
        foreach (var file in layout.ModelParts.Keys.Concat(layout.ViewParts.Where(p => p.Value.Length > 0).Select(p => p.Key)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var sb = new StringBuilder(header);
            if (layout.ModelParts.TryGetValue(file, out var modelPart) && modelPart.Length > 0)
                sb.Append("model {\n").Append(modelPart).Append("}\n");
            if (layout.ViewParts.TryGetValue(file, out var viewPart) && viewPart.Length > 0)
            {
                if (modelPart is { Length: > 0 }) sb.Append('\n');
                sb.Append("views {\n").Append(viewPart).Append("}\n");
            }
            files.Add(new GeneratedFile(file, sb.ToString()));
        }
        return files;
    }

    private static string SolutionDir(string? solution) => string.IsNullOrWhiteSpace(solution) ? "_other" : SafeFileName(solution);

    private static string ContainersFile(string? solution) => $"{SolutionDir(solution)}/2-containers/model.c4";

    private static void AssignComponentFiles(C4Model model, Layout layout)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var container in model.AllElements().Where(e => e.Kind == "container" && e.Children.Count > 0).OrderBy(e => e.Fqn, StringComparer.Ordinal))
        {
            var dir = $"{SolutionDir(container.OwningSolution)}/3-components";
            var name = $"{dir}/{SafeFileName(container.Id)}.c4";
            if (!used.Add(name)) name = $"{dir}/{SafeFileName(container.Fqn.Replace('.', '-'))}.c4";
            used.Add(name);
            layout.ComponentFiles[container] = name;
        }
    }

    /// <summary>Файл, в котором объявлен элемент (для размещения связей).</summary>
    private static string FileOf(C4Element element, Layout layout)
    {
        if (element.Parent is null) return LandscapeFile(element);

        // Внутри контейнера — файл компонентов этого контейнера.
        for (var e = element.Parent; e is not null; e = e.Parent)
            if (e.Kind == "container" && layout.ComponentFiles.TryGetValue(e, out var file)) return file;

        var root = element;
        while (root.Parent is not null) root = root.Parent;
        return root.Kind == "system" ? ContainersFile(element.OwningSolution) : LandscapeFile(root);
    }

    private static string LandscapeFile(C4Element root) => root.Kind switch
    {
        "system" => $"{LandscapeDir}/systems.c4",
        "actor" => $"{LandscapeDir}/actors.c4",
        "external_system" => $"{LandscapeDir}/external-systems.c4",
        "libraries" => $"{LandscapeDir}/shared-libs.c4",
        _ when InfraKinds.Contains(root.Kind) => $"{LandscapeDir}/infrastructure.c4",
        _ => $"{LandscapeDir}/other.c4",
    };

    private static void RenderLandscape(C4Model model, Layout layout)
    {
        foreach (var root in model.Roots.OrderBy(r => KindOrder(r.Kind)).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            var sb = layout.Model(LandscapeFile(root));
            if (sb.Length > 0) sb.Append('\n');
            // Содержимое систем раскладывается по солюшенам через extend.
            RenderElement(sb, root, 1, includeChildren: root.Kind != "system");
        }
    }

    private static void RenderSolutions(C4Model model, Layout layout)
    {
        foreach (var system in model.Roots.Where(r => r.Kind == "system").OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            foreach (var group in system.Children
                         .GroupBy(c => c.OwningSolution ?? "")
                         .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var sb = layout.Model(ContainersFile(group.Key));
                if (sb.Length > 0) sb.Append('\n');
                sb.Append($"  extend {system.Fqn} {{\n");
                var first = true;
                foreach (var child in group.OrderBy(c => KindOrder(c.Kind)).ThenBy(c => c.Id, StringComparer.Ordinal))
                {
                    if (!first) sb.Append('\n');
                    first = false;
                    // Компоненты контейнера уходят в 3-components.
                    RenderElement(sb, child, 2, includeChildren: !layout.ComponentFiles.ContainsKey(child));
                }
                sb.Append("  }\n");
            }
        }

        foreach (var (container, file) in layout.ComponentFiles.OrderBy(x => x.Value, StringComparer.Ordinal))
        {
            var sb = layout.Model(file);
            sb.Append($"  extend {container.Fqn} {{\n");
            var first = true;
            foreach (var child in container.Children.OrderBy(c => KindOrder(c.Kind)).ThenBy(c => c.Id, StringComparer.Ordinal))
            {
                if (!first) sb.Append('\n');
                first = false;
                RenderElement(sb, child, 2, includeChildren: true);
            }
            sb.Append("  }\n");
        }
    }

    private static void RenderRelations(C4Model model, Layout layout)
    {
        var byFqn = model.AllElements().ToDictionary(e => e.Fqn, StringComparer.Ordinal);
        var relations = model.Relations
            .GroupBy(r => (r.Source, r.Target, r.Kind, r.Title))
            .Select(g => g.First())
            .OrderBy(r => r.Source, StringComparer.Ordinal)
            .ThenBy(r => r.Target, StringComparer.Ordinal)
            .ThenBy(r => r.Title, StringComparer.Ordinal);

        var started = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relation in relations)
        {
            var source = byFqn.GetValueOrDefault(relation.Source);
            var target = byFqn.GetValueOrDefault(relation.Target);
            var sourceFile = source is null ? null : FileOf(source, layout);
            var targetFile = target is null ? null : FileOf(target, layout);
            var file = sourceFile is not null && !sourceFile.StartsWith(LandscapeDir, StringComparison.Ordinal) ? sourceFile
                : targetFile is not null && !targetFile.StartsWith(LandscapeDir, StringComparison.Ordinal) ? targetFile
                : $"{LandscapeDir}/relations.c4";

            var sb = layout.Model(file);
            if (started.Add(file)) sb.Append(sb.Length > 0 ? "\n  // ---------------------------------------------------------------- связи\n" : "");
            RenderRelation(sb, relation);
        }
    }

    // ------------------------------------------------------------------ views

    /// <summary>
    /// Заголовки view повторяют структуру папок: LikeC4 строит дерево навигации по « / » в title
    /// (https://likec4.dev/dsl/views/organize/). Пример: «Acme.Internal / 1-context / Acme · внутренний контур».
    /// </summary>
    private static string TreeTitle(params string[] segments) =>
        string.Join(" / ", segments.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().Replace("/", "∕")));

    private static void RenderViews(C4Model model, Layout layout, ViewsConfig views)
    {
        var auto = views.Auto;
        var overridden = views.Custom.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        bool Emit(string id) => !overridden.Contains(id);

        // Корень дерева: общий ландшафт.
        var landscape = layout.Views($"{LandscapeDir}/views.c4");
        if (auto.Landscape && Emit("index"))
        {
            landscape.Append("  view index {\n");
            landscape.Append($"    title {Str("Ландшафт · " + model.Title)}\n");
            landscape.Append("    include *\n");
            foreach (var libs in model.Roots.Where(r => r.Kind == "libraries")) landscape.Append($"    exclude {libs.Fqn}\n");
            landscape.Append("    autoLayout TopBottom\n  }\n");
        }

        foreach (var system in model.Roots.Where(r => r.Kind == "system" && r.Children.Count > 0).OrderBy(r => r.Id, StringComparer.Ordinal))
            if (auto.System && Emit($"system_{system.Id}"))
                AppendView(landscape, $"system_{system.Id}", system.Fqn, TreeTitle(LandscapeDir, "systems", system.Title), ["*"]);

        foreach (var libs in model.Roots.Where(r => r.Kind == "libraries"))
            if (Emit($"libs_{libs.Id}"))
                AppendView(landscape, $"libs_{libs.Id}", libs.Fqn, TreeTitle(LandscapeDir, "shared-libs", libs.Title), ["*"]);

        var byFqn = model.AllElements().ToDictionary(e => e.Fqn, StringComparer.Ordinal);
        foreach (var (solution, systems) in model.Solutions)
        {
            var dir = SolutionDir(solution);
            var viewPrefix = Util.Ids.ToId(solution);

            // Уровень 1: система с акторами, внешними системами и соседними системами.
            var context = layout.Views($"{dir}/1-context/views.c4");
            foreach (var fqn in systems)
            {
                var system = byFqn[fqn];
                if (!auto.System || !Emit($"context_{viewPrefix}_{system.Id}")) continue;
                if (context.Length > 0) context.Append('\n');
                context.Append($"  view context_{viewPrefix}_{system.Id} {{\n");
                context.Append($"    title {Str(TreeTitle(dir, "1-context", system.Title))}\n");
                context.Append($"    include {fqn}\n");
                context.Append($"    include -> {fqn} ->\n");
                context.Append("    autoLayout TopBottom\n  }\n");
            }

            // Уровень 2: контейнеры этого солюшена и всё, с чем они связаны.
            var containersViews = layout.Views($"{dir}/2-containers/views.c4");
            foreach (var fqn in systems)
            {
                var system = byFqn[fqn];
                var own = system.Children
                    .Where(c => c.Kind == "container" && c.InSolution(solution))
                    .OrderBy(c => c.Id, StringComparer.Ordinal)
                    .ToList();
                if (own.Count == 0) continue;

                var includes = own.Select(c => c.Fqn).Concat(own.Select(c => $"-> {c.Fqn} ->")).ToArray();
                if (auto.System && Emit($"containers_{viewPrefix}_{system.Id}"))
                    AppendView(containersViews, $"containers_{viewPrefix}_{system.Id}", fqn, TreeTitle(dir, "2-containers", system.Title), includes);

                // Окружение элемента с тегом focus (его ставит анализатор: основной мод, сервис в фокусе…):
                // всё в его системе и все связи с ним, сам он выделен цветом.
                foreach (var focus in own.Where(c => c.Tags.Contains("focus")))
                {
                    if (!Emit("focus_" + focus.Fqn.Replace('.', '_'))) continue;
                    containersViews.Append('\n');
                    containersViews.Append($"  view focus_{focus.Fqn.Replace('.', '_')} of {fqn} {{\n");
                    containersViews.Append($"    title {Str(TreeTitle(dir, "2-containers", "Окружение · " + focus.Title))}\n");
                    containersViews.Append("    include *\n");
                    containersViews.Append($"    include -> {focus.Fqn} ->\n");
                    containersViews.Append($"    style {focus.Fqn} {{\n      color green\n    }}\n");
                    containersViews.Append("    autoLayout TopBottom\n  }\n");
                }
            }

            // Уровень 3: ровно один view на сервис, независимо от архитектуры.
            // Слайсы вложенных компонентов (Host/Api → Features/*) раскрываются внутри того же view,
            // поэтому сервис из одного проекта и сервис Api/Application/Domain выглядят в дереве одинаково.
            foreach (var (container, file) in layout.ComponentFiles
                         .Where(x => string.Equals(x.Key.OwningSolution, solution, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(x => x.Key.Title, StringComparer.OrdinalIgnoreCase))
            {
                if (!auto.Container.Enabled || auto.Container.Except.Contains(container.Id)
                    || auto.Container.Except.Contains(container.Fqn)
                    || !Emit("components_" + container.Fqn.Replace('.', '_'))) continue;
                var includes = new List<string> { "*" };
                includes.AddRange(container.DescendantsAndSelf()
                    .Where(e => e != container && e.Children.Count > 0)
                    .Select(e => $"{e.Fqn}.*"));
                AppendView(layout.Views(file), "components_" + container.Fqn.Replace('.', '_'), container.Fqn,
                    TreeTitle(dir, "3-components", container.Title), includes);
            }
        }

        if (!views.Custom.Any(v => v.Enabled)) return;
        var filter = new ViewFilter(model);
        var custom = layout.Views("views/custom.c4");
        foreach (var view in views.Custom.Where(v => v.Enabled))
        {
            var selection = filter.Select(view);
            var rules = selection.Elements.Select(e => e.Fqn).ToList();
            var technology = view.Technology ? new List<string>() : selection.Relations
                .Select(r => $"{r.Source} -> {r.Target} with {{ technology '' }}")
                .Distinct().Order(StringComparer.Ordinal).ToList();
            if (custom.Length > 0) custom.Append('\n');
            custom.Append($"  view {view.Id} {{\n    title {Str(view.Title)}\n");
            foreach (var rule in rules) custom.Append($"    include {rule}\n");
            // LikeC4 соединяет все элементы вида. Связи между крайними соседями убираем явно; порядок правил важен.
            foreach (var (source, target) in selection.Hidden) custom.Append($"    exclude {source} -> {target}\n");
            foreach (var (source, target) in selection.Restored) custom.Append($"    include {source} -> {target}\n");
            foreach (var rule in technology) custom.Append($"    include {rule}\n");
            // LikeC4 автоматически добавляет общих предков. Явно выбранные системы оставляем.
            if (!view.GroupBySystems)
                foreach (var root in selection.Elements.Select(e => e.Root).Distinct())
                    if (byFqn[root].Kind == "system" && !rules.Contains(root)) custom.Append($"    exclude {root}\n");
            custom.Append("    autoLayout TopBottom\n  }\n");
        }
    }

    private static void AppendView(StringBuilder sb, string id, string scope, string title, IEnumerable<string> includes)
    {
        if (sb.Length > 0) sb.Append('\n');
        sb.Append($"  view {id} of {scope} {{\n");
        sb.Append($"    title {Str(title)}\n");
        foreach (var include in includes) sb.Append($"    include {include}\n");
        sb.Append("    autoLayout TopBottom\n  }\n");
    }

    // ------------------------------------------------------------------ запись

    /// <summary>Пишет изменённые файлы и удаляет сгенерированные ранее, которых больше нет. Возвращает список изменений.</summary>
    public static List<string> Sync(string outDir, IEnumerable<GeneratedFile> files, bool dryRun)
    {
        var changed = new List<string>();
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            var path = Path.GetFullPath(Path.Combine(outDir, file.RelativePath));
            expected.Add(path);
            var content = file.Content.Replace("\r\n", "\n");
            var existing = File.Exists(path) ? File.ReadAllText(path).Replace("\r\n", "\n") : null;
            if (existing == content) continue;

            changed.Add(file.RelativePath);
            if (dryRun) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        if (!Directory.Exists(outDir)) return changed;
        var manualDir = Path.GetFullPath(Path.Combine(outDir, "manual")) + Path.DirectorySeparatorChar;
        foreach (var path in Directory.EnumerateFiles(outDir, "*.c4", SearchOption.AllDirectories).Select(p => Path.GetFullPath(p)).ToList())
        {
            if (expected.Contains(path) || path.StartsWith(manualDir, StringComparison.OrdinalIgnoreCase)) continue;
            string firstLine;
            using (var reader = new StreamReader(path)) firstLine = reader.ReadLine() ?? "";
            if (!firstLine.StartsWith(Marker, StringComparison.Ordinal)) continue;

            changed.Add("удалён " + Path.GetRelativePath(outDir, path).Replace('\\', '/'));
            if (!dryRun) File.Delete(path);
        }

        if (!dryRun) DeleteEmptyDirectories(outDir);
        return changed;
    }

    private static void DeleteEmptyDirectories(string dir)
    {
        foreach (var sub in Directory.GetDirectories(dir))
        {
            DeleteEmptyDirectories(sub);
            if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub);
        }
    }

    public static void EnsureManualFile(string outDir, C4Model model)
    {
        var path = Path.Combine(outDir, "manual", "manual.c4");
        if (File.Exists(path)) return;

        var sample = model.AllElements().FirstOrDefault(e => e.Kind == "container")?.Fqn ?? "system.container";
        var content = $$"""
            // Ручная часть модели. c4gen НИКОГДА не трогает папку manual/.
            // Сюда — то, что нельзя вывести из кода. Простое (акторы, внешние системы, описания, связи)
            // удобнее задавать в c4gen.json — тогда оно попадёт в нужные файлы уровней.
            //
            // model {
            //   extend {{sample}} {
            //     -> client 'уведомляет'
            //   }
            // }
            //
            // views {
            //   view registration_flow {
            //     title 'Регистрация клиента'
            //     include {{sample}}
            //     include -> {{sample}} ->
            //   }
            // }

            """;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.Replace("\r\n", "\n"), new UTF8Encoding(false));
    }

    // ------------------------------------------------------------------ рендер

    private static string[] MergeStyle(string[] basis, params (string Key, string? Value)[] edits)
    {
        var lines = basis.ToList();
        foreach (var (key, value) in edits)
        {
            if (value is null) continue;
            var index = lines.FindIndex(line => line.StartsWith(key + " ", StringComparison.Ordinal));
            if (index >= 0) lines[index] = key + " " + value;
            else lines.Add(key + " " + value);
        }
        return lines.ToArray();
    }

    public static string? DefaultRelationStyle(string kind, string property) =>
        RelationshipKinds.FirstOrDefault(x => x.Kind == kind).Style?
            .FirstOrDefault(line => line.StartsWith(property + " ", StringComparison.Ordinal))?[(property.Length + 1)..];

    private static string RenderSpec(C4Model model, C4GenConfig config)
    {
        var sb = new StringBuilder();
        sb.Append("specification {\n");
        var elements = ElementKinds.ToDictionary(x => x.Kind, x => x.Style);
        foreach (var resource in config.ResourceKinds.Where(k => !k.BuiltIn))
        {
            var basis = resource.Base.ToLowerInvariant() switch
            {
                "external" => "external_system", "search" => "database", var other => other
            };
            elements.Add(Ids.ToId(resource.Id), MergeStyle(elements[basis],
                ("shape", resource.Shape), ("color", resource.Color)));
        }
        foreach (var (kind, style) in elements)
        {
            if (style.Length == 0)
            {
                sb.Append($"  element {kind}\n");
                continue;
            }
            sb.Append($"  element {kind} {{\n    style {{\n");
            foreach (var line in style) sb.Append($"      {line}\n");
            sb.Append("    }\n  }\n");
        }

        // Виды связей уровня 2: по ним легко отфильтровать view (include * where kind is grpc) и отличить на схеме.
        sb.Append('\n');
        var relations = RelationshipKinds.ToDictionary(x => x.Kind, x => x.Style);
        foreach (var (kind, style) in model.RelationshipStyles)
            relations.TryAdd(kind, style.ToArray());
        foreach (var def in config.RelationKinds)
        {
            var key = Ids.ToId(def.Id);
            relations[key] = MergeStyle(relations.GetValueOrDefault(key) ?? [],
                ("color", def.Color), ("line", def.Line), ("head", def.Head),
                ("technology", string.IsNullOrWhiteSpace(def.Technology) ? null : Str(def.Technology)));
        }
        foreach (var (kind, lines) in relations)
        {
            if (lines.Length == 0)
            {
                sb.Append($"  relationship {kind}\n");
                continue;
            }
            sb.Append($"  relationship {kind} {{\n");
            foreach (var line in lines) sb.Append($"    {line}\n");
            sb.Append("  }\n");
        }

        var definitions = config.TagDefinitions.ToDictionary(t => Ids.ToId(t.Id));
        var tags = model.AllElements().SelectMany(e => e.Tags)
            .Concat(definitions.Keys)
            .Concat(model.Relations.SelectMany(r => r.Tags ?? Array.Empty<string>()))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (tags.Count > 0) sb.Append('\n');
        foreach (var tag in tags)
        {
            sb.Append($"  tag {tag}");
            if (definitions.GetValueOrDefault(tag)?.Color is { } color) sb.Append($" {{ color {color} }}");
            sb.Append('\n');
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    private static void RenderElement(StringBuilder sb, C4Element element, int depth, bool includeChildren)
    {
        var pad = new string(' ', depth * 2);
        var inner = pad + "  ";
        sb.Append($"{pad}{element.Id} = {element.DiagramKind ?? element.Kind} {Str(element.Title)}");

        var children = includeChildren ? element.Children : [];
        var hasBody = element.Tags.Count > 0 || !string.IsNullOrWhiteSpace(element.Technology)
                      || !string.IsNullOrWhiteSpace(element.Description) || element.Metadata.Count > 0
                      || children.Count > 0;
        if (!hasBody)
        {
            sb.Append('\n');
            return;
        }

        sb.Append(" {\n");
        if (element.Tags.Count > 0) sb.Append(inner).Append(string.Join(' ', element.Tags.Select(t => "#" + t))).Append('\n');
        if (!string.IsNullOrWhiteSpace(element.Technology)) sb.Append($"{inner}technology {Str(element.Technology)}\n");
        if (!string.IsNullOrWhiteSpace(element.Description)) sb.Append($"{inner}description {Str(element.Description)}\n");
        // Чужая инфраструктура (owner: external) — приглушённая, как внешние системы.
        if (element.Tags.Contains("external") && element.Kind != "external_system")
            sb.Append($"{inner}style {{\n{inner}  color muted\n{inner}}}\n");
        if (element.Metadata.Count > 0)
        {
            sb.Append($"{inner}metadata {{\n");
            foreach (var (key, value) in element.Metadata) sb.Append($"{inner}  {key} {Str(value)}\n");
            sb.Append($"{inner}}}\n");
        }

        foreach (var child in children.OrderBy(c => KindOrder(c.Kind)).ThenBy(c => c.Id, StringComparer.Ordinal))
        {
            sb.Append('\n');
            RenderElement(sb, child, depth + 1, includeChildren: true);
        }
        sb.Append($"{pad}}}\n");
    }

    private static void RenderRelation(StringBuilder sb, C4Relation relation)
    {
        var arrow = relation.Kind is null ? "->" : $"-[{relation.Kind}]->";
        sb.Append($"  {relation.Source} {arrow} {relation.Target}");
        if (!string.IsNullOrWhiteSpace(relation.Title)) sb.Append(' ').Append(Str(relation.Title));

        var tags = relation.Tags ?? Array.Empty<string>();
        var hasBody = tags.Count > 0 || !string.IsNullOrWhiteSpace(relation.Technology) || !string.IsNullOrWhiteSpace(relation.Description);
        if (!hasBody)
        {
            sb.Append('\n');
            return;
        }

        sb.Append(" {\n");
        if (tags.Count > 0) sb.Append("    ").Append(string.Join(' ', tags.Select(t => "#" + t))).Append('\n');
        if (!string.IsNullOrWhiteSpace(relation.Technology)) sb.Append($"    technology {Str(relation.Technology)}\n");
        if (!string.IsNullOrWhiteSpace(relation.Description)) sb.Append($"    description {Str(relation.Description)}\n");
        sb.Append("  }\n");
    }

    private static int KindOrder(string kind) => kind switch
    {
        "actor" => 0,
        "system" => 1,
        "external_system" => 2,
        "container" => 3,
        "component" => 4,
        "database" => 5,
        "queue" => 6,
        "cache" => 7,
        "storage" => 8,
        "identity" => 9,
        "libraries" => 10,
        _ => 11,
    };

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static string Str(string? value) =>
        "'" + (value ?? "")
            .Replace("\\", "\\\\")
            .Replace("'", "\\'")
            .Replace("\r", " ")
            .Replace("\n", " ") + "'";
}
