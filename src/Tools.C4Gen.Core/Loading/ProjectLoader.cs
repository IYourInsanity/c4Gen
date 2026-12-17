using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Loading;

/// <summary>
/// Вычисляет проекты через MSBuild (учитывает Directory.Build.props, CPM, условия, глобы Compile).
/// Если вычисление падает — разбирает csproj как XML, чтобы проект всё равно попал в модель.
/// Транзитивно подтягивает проекты, на которые есть ProjectReference, даже если их нет в решении.
/// </summary>
internal static class ProjectLoader
{
    private static readonly string[] C4Keys = ["C4System", "C4Name", "C4Id", "C4Description", "C4Tags", "C4Kind", "C4Ignore"];
    private static readonly Regex ProtoService = new(@"^\s*service\s+(\w+)\s*\{", RegexOptions.Multiline);

    public static Dictionary<string, ProjectInfo> LoadAll(
        IReadOnlyList<SolutionEntry> entries, string solutionDir, List<string> warnings, Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Path, string Folder, bool InSolution)>();
        var solutionsByPath = entries
            .GroupBy(e => e.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Solution).Where(s => s.Length > 0).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries) queue.Enqueue((entry.FullPath, entry.Folder, true));

        using var collection = new ProjectCollection();
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (path, folder, inSolution) = queue.Dequeue();
            if (result.ContainsKey(path)) continue;
            if (!File.Exists(path))
            {
                warnings.Add($"Проект не найден на диске: {path}");
                continue;
            }

            ProjectInfo info;
            try
            {
                info = LoadWithMsBuild(collection, path);
            }
            catch (Exception ex)
            {
                warnings.Add($"MSBuild не смог вычислить {Path.GetFileName(path)} ({ex.GetType().Name}: {FirstLine(ex.Message)}) — разобран как XML.");
                info = LoadFromXml(path);
            }

            info.SolutionFolder = folder;
            info.InSolution = inSolution;
            if (solutionsByPath.TryGetValue(path, out var solutions)) info.Solutions.AddRange(solutions);
            info.RelativePath = Path.GetRelativePath(solutionDir, path).Replace('\\', '/');
            result[path] = info;

            log?.Invoke($"{info.Name} ({info.Kind}, refs={info.ProjectReferences.Count}, pkgs={info.Packages.Count}, cs={info.SourceFiles.Count})");

            foreach (var reference in info.ProjectReferences)
                if (!result.ContainsKey(reference)) queue.Enqueue((reference, "", false));
        }

        return result;
    }

    private static ProjectInfo LoadWithMsBuild(ProjectCollection collection, string path)
    {
        var globals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Debug",
            ["DesignTimeBuild"] = "true",
        };

        var project = Evaluate(collection, path, globals);
        try
        {
            var tfm = project.GetPropertyValue("TargetFramework");
            if (string.IsNullOrWhiteSpace(tfm))
            {
                // Мульти-таргетинг: элементы вычисляем для первого TFM.
                var first = project.GetPropertyValue("TargetFrameworks")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
                if (first is not null)
                {
                    collection.UnloadProject(project);
                    globals["TargetFramework"] = first;
                    project = Evaluate(collection, path, globals);
                    tfm = first;
                }
            }

            var dir = Path.GetDirectoryName(path)!;
            var info = new ProjectInfo
            {
                Name = Path.GetFileNameWithoutExtension(path),
                FullPath = path,
                TargetFramework = tfm ?? "",
                LoadedWithMsBuild = true,
                Description = CleanDescription(project.GetPropertyValue("Description")),
            };

            foreach (var key in C4Keys)
            {
                var value = project.GetPropertyValue(key);
                if (!string.IsNullOrWhiteSpace(value)) info.C4Properties[key] = value;
            }

            info.ProjectReferences.AddRange(project.GetItems("ProjectReference")
                .Select(i => Paths.Combine(dir, i.EvaluatedInclude))
                .Distinct(StringComparer.OrdinalIgnoreCase));

            info.Packages.AddRange(project.GetItems("PackageReference")
                .Select(i => i.EvaluatedInclude)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase));

            info.SourceFiles.AddRange(project.GetItems("Compile")
                .Select(i => Paths.Combine(dir, i.EvaluatedInclude))
                .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !Paths.IsInBuildOutput(f) && File.Exists(f))
                .Distinct(StringComparer.OrdinalIgnoreCase));

            foreach (var proto in project.GetItems("Protobuf"))
                AddProtoFacts(info, Paths.Combine(dir, proto.EvaluatedInclude), proto.GetMetadataValue("GrpcServices"));

            // Сгенерированные OpenAPI-клиенты (Microsoft.Extensions.ApiDescription.Client / NSwag).
            foreach (var item in project.GetItems("OpenApiReference"))
                info.ApiReferences.Add(ApiReference(dir, item.EvaluatedInclude));
            foreach (var item in project.GetItems("OpenApiProjectReference"))
                info.ApiReferences.Add("project:" + Paths.Combine(dir, item.EvaluatedInclude));

            info.Kind = ProjectClassifier.Classify(info, new BuildProps(
                IsTest: ProjectClassifier.IsTrue(project.GetPropertyValue("IsTestProject")),
                IsAspireHost: ProjectClassifier.IsTrue(project.GetPropertyValue("IsAspireHost")),
                IsWeb: ProjectClassifier.IsTrue(project.GetPropertyValue("UsingMicrosoftNETSdkWeb")),
                IsWorker: ProjectClassifier.IsTrue(project.GetPropertyValue("UsingMicrosoftNETSdkWorker")),
                OutputType: project.GetPropertyValue("OutputType") ?? ""));

            return info;
        }
        finally
        {
            collection.UnloadProject(project);
        }
    }

    private static Project Evaluate(ProjectCollection collection, string path, Dictionary<string, string> globals) =>
        Project.FromFile(path, new ProjectOptions
        {
            GlobalProperties = globals,
            ProjectCollection = collection,
            LoadSettings = ProjectLoadSettings.IgnoreMissingImports
                           | ProjectLoadSettings.IgnoreInvalidImports
                           | ProjectLoadSettings.IgnoreEmptyImports,
        });

    /// <summary>Запасной вариант: без MSBuild, только то, что явно написано в csproj.</summary>
    internal static ProjectInfo LoadFromXml(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var info = new ProjectInfo { Name = Path.GetFileNameWithoutExtension(path), FullPath = path };

        XElement root;
        try
        {
            root = XDocument.Load(path).Root ?? throw new InvalidDataException("пустой файл проекта");
        }
        catch (Exception)
        {
            info.Kind = ProjectClassifier.Classify(info, new BuildProps(false, false, false, false, ""));
            return info;
        }

        IEnumerable<XElement> All(string name) => root.Descendants().Where(e => e.Name.LocalName == name);
        string? Prop(string name) => All(name).Select(e => e.Value.Trim()).LastOrDefault(v => v.Length > 0);

        var sdk = (string?)root.Attribute("Sdk")
                  ?? All("Sdk").Select(e => (string?)e.Attribute("Name")).FirstOrDefault(n => n is not null)
                  ?? "";

        info.TargetFramework = Prop("TargetFramework") ?? Prop("TargetFrameworks")?.Split(';')[0] ?? "";
        info.Description = CleanDescription(Prop("Description"));
        foreach (var key in C4Keys)
            if (Prop(key) is { } value) info.C4Properties[key] = value;

        info.ProjectReferences.AddRange(All("ProjectReference")
            .Select(e => (string?)e.Attribute("Include"))
            .OfType<string>()
            .Select(i => Paths.Combine(dir, i))
            .Distinct(StringComparer.OrdinalIgnoreCase));

        info.Packages.AddRange(All("PackageReference")
            .Select(e => (string?)e.Attribute("Include"))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase));

        if (!path.EndsWith(".esproj", StringComparison.OrdinalIgnoreCase))
            info.SourceFiles.AddRange(EnumerateSources(dir));

        foreach (var proto in All("Protobuf"))
        {
            var include = (string?)proto.Attribute("Include");
            if (include is null) continue;
            var mode = (string?)proto.Attribute("GrpcServices")
                       ?? proto.Elements().FirstOrDefault(e => e.Name.LocalName == "GrpcServices")?.Value;
            AddProtoFacts(info, Paths.Combine(dir, include), mode);
        }

        foreach (var item in All("OpenApiReference").Select(e => (string?)e.Attribute("Include")).OfType<string>())
            info.ApiReferences.Add(ApiReference(dir, item));
        foreach (var item in All("OpenApiProjectReference").Select(e => (string?)e.Attribute("Include")).OfType<string>())
            info.ApiReferences.Add("project:" + Paths.Combine(dir, item));

        info.Kind = ProjectClassifier.Classify(info, new BuildProps(
            IsTest: ProjectClassifier.IsTrue(Prop("IsTestProject")),
            IsAspireHost: ProjectClassifier.IsTrue(Prop("IsAspireHost")),
            IsWeb: sdk.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase),
            IsWorker: sdk.Contains("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase),
            OutputType: Prop("OutputType") ?? (sdk.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) ? "Exe" : "")));
        return info;
    }

    private static IEnumerable<string> EnumerateSources(string projectDir)
    {
        if (!Directory.Exists(projectDir)) return [];

        // Не заходим в папки вложенных проектов.
        var nested = Directory.EnumerateFiles(projectDir, "*.*proj", SearchOption.AllDirectories)
            .Where(f => !f.Contains("node_modules", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetDirectoryName(f))
            .OfType<string>()
            .Where(d => !string.Equals(Path.TrimEndingDirectorySeparator(d), Path.TrimEndingDirectorySeparator(projectDir), StringComparison.OrdinalIgnoreCase))
            .Select(Paths.WithTrailingSeparator)
            .ToList();

        return Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Paths.IsInBuildOutput(f)
                        && !f.Contains("node_modules", StringComparison.OrdinalIgnoreCase)
                        && !nested.Any(n => f.StartsWith(n, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>
    /// Server/Client из .proto. Режим Both (по умолчанию) ничего не значит — его часто ставят в общий
    /// контракт-проект, поэтому в таком случае полагаемся на код (класс XBase / XClient).
    /// </summary>
    internal static void AddProtoFacts(ProjectInfo info, string protoPath, string? grpcServices)
    {
        if (!File.Exists(protoPath)) return;
        var mode = string.IsNullOrWhiteSpace(grpcServices) ? "Both" : grpcServices.Trim();
        var kind = mode.Equals("Server", StringComparison.OrdinalIgnoreCase) ? FactKind.GrpcServer
            : mode.Equals("Client", StringComparison.OrdinalIgnoreCase) ? FactKind.GrpcClient
            : (FactKind?)null;
        if (kind is null) return;

        foreach (Match m in ProtoService.Matches(File.ReadAllText(protoPath)))
            info.Facts.Add(new SourceFact(kind.Value, m.Groups[1].Value, protoPath, "proto"));
    }

    /// <summary>Include бывает путём к файлу или URL — URL оставляем как есть.</summary>
    private static string ApiReference(string dir, string include) =>
        Uri.TryCreate(include, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https")
            ? include
            : Paths.Combine(dir, include);

    private static string? CleanDescription(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() == "Package Description" ? null : value.Trim();

    private static string FirstLine(string message) => message.Split('\n', 2)[0].Trim();
}
