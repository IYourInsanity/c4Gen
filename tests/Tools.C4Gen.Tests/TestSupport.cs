using System.Runtime.CompilerServices;
using Microsoft.Build.Locator;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

internal static class MsBuildSetup
{
    /// <summary>MSBuild из установленного SDK — до первого обращения к Microsoft.Build (интеграционный тест).</summary>
    [ModuleInitializer]
    internal static void Register()
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
    }
}

/// <summary>Временная папка с файлами; удаляется после теста.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "c4gen-tests", Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string Write(string relative, string content)
    {
        var full = System.IO.Path.Combine(Path, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public ProjectInfo Project(string name, ProjectKind kind = ProjectKind.WebApi, params string[] sources)
    {
        var project = new ProjectInfo { Name = name, FullPath = System.IO.Path.Combine(Path, name + ".csproj"), Kind = kind };
        foreach (var source in sources) project.SourceFiles.Add(source);
        return project;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

internal static class Fixture
{
    /// <summary>JSON с комментариями (c4gen.json фикстур — JSONC, 0.7.9) → дерево для правки в тесте.</summary>
    public static System.Text.Json.Nodes.JsonNode? Json(string path) =>
        System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path), null,
            new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });

    /// <summary>Путь от корня репозитория (папка с Tools.C4Gen.slnx).</summary>
    public static string RepoPath(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "Tools.C4Gen.slnx")))
                return System.IO.Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
        throw new InvalidOperationException("корень репозитория не найден");
    }

    /// <summary>tests/fixtures/&lt;name&gt; — ищется вверх от папки сборки тестов.</summary>
    public static string Path(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = System.IO.Path.Combine(dir.FullName, "tests", "fixtures", name);
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException($"Стенд tests/fixtures/{name} не найден от {AppContext.BaseDirectory}");
    }

    /// <summary>Копия стенда во временную папку: генерация пишет docs/c4 и кэш, исходники не трогаем.</summary>
    public static TempDir Copy(string name)
    {
        var source = Path(name);
        var temp = new TempDir();
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = System.IO.Path.GetRelativePath(source, file);
            if (relative.Split(System.IO.Path.DirectorySeparatorChar).Any(s => s is "bin" or "obj" or "docs")) continue;
            var target = System.IO.Path.Combine(temp.Path, relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        return temp;
    }
}
