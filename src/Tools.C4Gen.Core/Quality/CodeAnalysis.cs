using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Orchestration;

namespace Tools.C4Gen.Quality;

/// <summary>
/// Настройки проверки кода сторонними Roslyn-анализаторами — из analyzers.dotnet.settings (схема — dotnet.config.schema.json).
/// Списки можно писать массивом или строкой через запятую (так их правит форма Desktop).
/// </summary>
public sealed record CodeAnalysisSettings
{
    public const string PackagesKey = "codeAnalyzers";
    public const string RulesKey = "codeAnalysisRules";
    public const string ExcludeKey = "codeAnalysisExclude";
    public const string ConfigKey = "codeAnalysisConfig";
    public const string TimeoutKey = "codeAnalysisTimeout";

    /// <summary>Ключи analyzers.dotnet.settings, которые правятся в «Качество › Настройки» (0.7.26), в порядке формы.</summary>
    public static readonly IReadOnlyList<string> Keys = [PackagesKey, RulesKey, ExcludeKey, ConfigKey, TimeoutKey];

    /// <summary>Путь analyzers.&lt;analyzer&gt;.&lt;section&gt;.&lt;key&gt; — настройка проверки кода.</summary>
    public static bool IsKey(string analyzer, string section, string key) =>
        string.Equals(analyzer, FragmentBridge.AnalyzerId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(section, "settings", StringComparison.OrdinalIgnoreCase)
        && Keys.Contains(key.TrimEnd(']'), StringComparer.Ordinal);

    /// <summary>Пакеты анализаторов: «Id» (последняя версия) или «Id@версия».</summary>
    public List<string> Packages { get; init; } = ["SonarAnalyzer.CSharp"];
    /// <summary>Какие правила брать (маски id). Пусто — все, кроме исключённых.</summary>
    public List<string> Rules { get; init; } = [];
    /// <summary>
    /// Какие правила пропускать: по умолчанию предупреждения компилятора (CS), сбои анализаторов (AD), стиль (IDE)
    /// и встроенные CA — их и так видно в IDE, а в отчёт они принесли бы шум.
    /// </summary>
    public List<string> ExcludeRules { get; init; } = ["CS*", "AD*", "IDE*", "CA*"];
    /// <summary>.globalconfig с уровнями правил (путь от папки c4gen.json) или null.</summary>
    public string? GlobalConfig { get; init; }
    /// <summary>Сколько ждать сборку одного солюшена.</summary>
    public int TimeoutMinutes { get; init; } = 30;

    public static CodeAnalysisSettings From(C4GenConfig config)
    {
        var settings = config.Analyzers.GetValueOrDefault(FragmentBridge.AnalyzerId)?.Settings;
        var defaults = new CodeAnalysisSettings();
        if (settings is null) return defaults;

        var timeout = Number(settings[TimeoutKey]) is { } minutes && minutes >= 1 ? (int)minutes : defaults.TimeoutMinutes;
        var globalConfig = settings[ConfigKey] is JsonValue c && c.TryGetValue<string>(out var path) && !string.IsNullOrWhiteSpace(path)
            ? Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(config.BaseDirectory is { Length: > 0 } dir ? dir : ".", path))
            : null;
        return new CodeAnalysisSettings
        {
            Packages = List(settings, PackagesKey) ?? defaults.Packages,
            Rules = List(settings, RulesKey) ?? defaults.Rules,
            ExcludeRules = List(settings, ExcludeKey) ?? defaults.ExcludeRules,
            GlobalConfig = globalConfig,
            TimeoutMinutes = timeout,
        };
    }

    /// <summary>
    /// Число из настройки: JSON-число любого типа или строка «45».
    /// TryGetValue&lt;double&gt; не годится: узел, созданный из int (форма Desktop, код), double не отдаёт.
    /// </summary>
    internal static double? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        var text = value.GetValueKind() switch
        {
            JsonValueKind.Number => value.ToJsonString(),
            JsonValueKind.String => value.GetValue<string>(),
            _ => null,
        };
        return double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    /// <summary>Массив строк или строка «a, b; c». Нет ключа — null (берётся умолчание).</summary>
    internal static List<string>? List(JsonObject settings, string key) => settings[key] switch
    {
        JsonArray array => array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null)
            .OfType<string>().Where(s => s.Length > 0).ToList(),
        JsonValue value when value.TryGetValue<string>(out var text) => text
            .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        _ => null,
    };
}

/// <summary>Последний прогон проверки кода — &lt;out&gt;/.c4gen/roslyn/run.json.</summary>
public sealed class CodeAnalysisRun
{
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    /// <summary>Анализаторы с версиями: «SonarAnalyzer.CSharp 10.4.0».</summary>
    public List<string> Analyzers { get; set; } = [];
    public List<CodeAnalysisTarget> Targets { get; set; } = [];
    /// <summary>Сколько отчётов SARIF записано.</summary>
    public int Reports { get; set; }
}

public sealed class CodeAnalysisTarget
{
    /// <summary>Солюшен или проект — относительно корня профиля.</summary>
    public string Path { get; set; } = "";
    public bool Succeeded { get; set; }
    public string? Error { get; set; }
    public double Seconds { get; set; }
}

/// <summary>
/// Проверка кода сторонними Roslyn-анализаторами (по умолчанию Sonar) без правки репозитория.
/// <list type="number">
/// <item>Пакеты анализаторов восстанавливаются во временный проект вне репозитория (NuGet-кэш пользователя, его фиды).</item>
/// <item>c4gen пишет свой .targets: перед CoreCompile добавляет DLL анализаторов и ErrorLog в &lt;out&gt;/.c4gen/roslyn.</item>
/// <item>dotnet build каждого солюшена с CustomAfterMicrosoftCommonTargets — компилирует сам MSBuild, со всеми ссылками,
/// генераторами и .editorconfig репозитория; предупреждения как ошибки выключены, чтобы находки не роняли сборку.</item>
/// <item>Отчёты читает ExternalReports как источник «roslyn» — при каждой генерации, пока не устареют.</item>
/// </list>
/// Пакеты в репозиторий и в поставку c4gen не попадают.
/// </summary>
public static class CodeAnalysis
{
    public const string SourceName = "roslyn";
    public const string RunFile = "run.json";

    public static string DirOf(string outDir) => Path.Combine(outDir, ".c4gen", "roslyn");

    public static CodeAnalysisRun? LoadRun(string outDir)
    {
        var path = Path.Combine(DirOf(outDir), RunFile);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<CodeAnalysisRun>(File.ReadAllText(path), C4GenConfig.JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Собрать солюшены профиля с анализаторами и записать отчёты. Проблемы — в notes, не исключениями.</summary>
    public static CodeAnalysisRun Run(EngineResult r, Action<string> progress, List<string> notes, CancellationToken ct)
    {
        var settings = CodeAnalysisSettings.From(r.Config);
        var dir = DirOf(r.OutputDir);
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir, "*.sarif")) File.Delete(old);

        var run = new CodeAnalysisRun { StartedAt = DateTimeOffset.Now };
        progress($"анализаторы кода: {string.Join(", ", settings.Packages)}");
        var packages = Restore(settings.Packages, notes, ct);
        run.Analyzers = packages.Select(p => $"{p.Id} {p.Version}").ToList();
        var dlls = packages.SelectMany(p => p.Dlls).ToList();
        if (dlls.Count == 0)
        {
            notes.Add("Проверка кода: нет ни одной DLL анализатора — сборка не запускалась.");
            return Save(dir, run);
        }
        if (settings.GlobalConfig is { } globalConfig && !File.Exists(globalConfig))
            notes.Add($"Проверка кода: {CodeAnalysisSettings.ConfigKey} «{globalConfig}» не найден — уровни правил по умолчанию.");

        var targetsPath = Path.Combine(dir, "c4gen-roslyn.targets");
        File.WriteAllText(targetsPath, Targets(dlls, dir, settings.GlobalConfig is { } g && File.Exists(g) ? g : null), new UTF8Encoding(false));

        var targets = BuildTargets(r);
        if (targets.Count == 0) notes.Add("Проверка кода: в профиле нет солюшенов и проектов .NET.");
        var index = 0;
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            index++;
            var relative = Relative(r.RootDir, target);
            progress($"dotnet build [{index}/{targets.Count}] {relative}");
            var watch = Stopwatch.StartNew();
            var (code, output, error) = PackageAudit.Run("dotnet", BuildArguments(target, targetsPath), r.RootDir,
                TimeSpan.FromMinutes(settings.TimeoutMinutes), ct);
            var item = new CodeAnalysisTarget { Path = relative, Succeeded = code == 0, Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1) };
            if (code != 0)
            {
                var errors = ErrorLines(output, error);
                item.Error = errors.Count > 0 ? string.Join(" | ", errors) : PackageAudit.FirstLine(error, output);
                notes.Add($"Проверка кода: сборка {relative} не прошла (код {code}) — находки только по собравшимся проектам. {item.Error}");
            }
            run.Targets.Add(item);
        }
        return Save(dir, run);
    }

    private static CodeAnalysisRun Save(string dir, CodeAnalysisRun run)
    {
        run.FinishedAt = DateTimeOffset.Now;
        run.Reports = Directory.EnumerateFiles(dir, "*.sarif").Count();
        File.WriteAllText(Path.Combine(dir, RunFile), JsonSerializer.Serialize(run, C4GenConfig.JsonOptions), new UTF8Encoding(false));
        return run;
    }

    /// <summary>Солюшены профиля; без них — проекты .NET (кроме фронтов).</summary>
    internal static List<string> BuildTargets(EngineResult r)
    {
        if (r.Solutions.Count > 0) return r.Solutions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return r.Projects.Values
            .Where(p => !p.IsFrontend && p.FullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.FullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Глобальные свойства побеждают свойства проекта: анализаторы включены, предупреждения не ошибки, встроенные CA и стиль
    /// выключены (быстрее и тише). Сборка не инкрементальная: иначе CoreCompile пропустится и отчёта не будет.
    /// </summary>
    internal static string BuildArguments(string target, string targetsPath) =>
        $"build \"{target}\" --no-incremental -nologo -v:minimal -clp:NoSummary " +
        $"\"-p:CustomAfterMicrosoftCommonTargets={targetsPath}\" " +
        "-p:RunAnalyzers=true -p:RunAnalyzersDuringBuild=true " +
        "-p:TreatWarningsAsErrors=false -p:CodeAnalysisTreatWarningsAsErrors=false -p:MSBuildTreatWarningsAsErrors=false " +
        "-p:EnableNETAnalyzers=false -p:EnforceCodeStyleInBuild=false";

    /// <summary>
    /// Цель перед CoreCompile (после её зависимостей): DLL анализаторов, ErrorLog на проект и TargetFramework,
    /// WarningsAsErrors пустой (его нельзя очистить глобальным свойством), .globalconfig — в EditorConfigFiles.
    /// </summary>
    internal static string Targets(IEnumerable<string> analyzerDlls, string reportDir, string? globalConfig)
    {
        static string X(string s) => SecurityElement.Escape(s) ?? s;
        var report = Path.Combine(reportDir, "$(MSBuildProjectName)-$([MSBuild]::StableStringHash($(MSBuildProjectFullPath)))-$(TargetFramework).sarif");
        var sb = new StringBuilder();
        sb.Append("<Project>\n");
        sb.Append("  <!-- c4gen: проверка кода сторонними анализаторами. Файл создаётся заново при каждом запуске. -->\n");
        sb.Append("  <Target Name=\"C4GenCodeAnalysis\" BeforeTargets=\"CoreCompile\" Condition=\"'$(Language)' == 'C#'\">\n");
        sb.Append("    <PropertyGroup>\n");
        sb.Append($"      <ErrorLog>{X(report)},version=2.1</ErrorLog>\n");
        sb.Append("      <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n");
        sb.Append("      <WarningsAsErrors></WarningsAsErrors>\n");
        sb.Append("    </PropertyGroup>\n");
        sb.Append("    <ItemGroup>\n");
        foreach (var dll in analyzerDlls) sb.Append($"      <Analyzer Include=\"{X(dll)}\" />\n");
        if (globalConfig is not null) sb.Append($"      <EditorConfigFiles Include=\"{X(globalConfig)}\" />\n");
        sb.Append("    </ItemGroup>\n");
        sb.Append("  </Target>\n");
        sb.Append("</Project>\n");
        return sb.ToString();
    }

    /// <summary>Источник «roslyn» для ExternalReports: есть прогон и явного источника с тем же именем нет.</summary>
    internal static (ExternalReportConfig Source, List<string> Files)? AutoSource(EngineResult r)
    {
        var dir = DirOf(r.OutputDir);
        if (!File.Exists(Path.Combine(dir, RunFile))) return null;
        if (r.Config.Quality.External.Any(e => string.Equals(e.Name, SourceName, StringComparison.OrdinalIgnoreCase))) return null;
        var settings = CodeAnalysisSettings.From(r.Config);
        var source = new ExternalReportConfig
        {
            Name = SourceName,
            Files = [Path.Combine(dir, "*.sarif")],
            Rules = settings.Rules,
            ExcludeRules = settings.ExcludeRules,
        };
        return (source, Directory.EnumerateFiles(dir, "*.sarif").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList());
    }

    // ================================================================== пакеты

    internal sealed record AnalyzerPackage(string Id, string Version, List<string> Dlls);

    /// <summary>
    /// Восстановить пакеты во временный проект (вне репозитория — без его Directory.Build.props и Central Package Management)
    /// и взять DLL из analyzers/ (C#; для roslynX.Y — самая новая).
    /// </summary>
    private static List<AnalyzerPackage> Restore(IReadOnlyList<string> specs, List<string> notes, CancellationToken ct)
    {
        var requested = specs.Select(ParseSpec).Where(s => s.Id.Length > 0).ToList();
        if (requested.Count == 0) return [];

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", requested.Select(s => $"{s.Id}@{s.Version}")))))[..12];
        var work = Path.Combine(Path.GetTempPath(), "c4gen-roslyn", key);
        Directory.CreateDirectory(work);
        var project = Path.Combine(work, "c4gen-analyzers.csproj");
        File.WriteAllText(project, RestoreProject(requested), new UTF8Encoding(false));

        var (code, output, error) = PackageAudit.Run("dotnet", $"restore \"{project}\" -nologo -v:quiet -p:ManagePackageVersionsCentrally=false",
            work, TimeSpan.FromMinutes(10), ct);
        var assets = Path.Combine(work, "obj", "project.assets.json");
        if (code != 0 || !File.Exists(assets))
        {
            notes.Add($"Проверка кода: пакеты анализаторов не восстановились (код {code}). {PackageAudit.FirstLine(error, output)}");
            return [];
        }
        return FromAssets(File.ReadAllText(assets), requested.Select(s => s.Id).ToList(), notes);
    }

    /// <summary>«Id» или «Id@версия» (версия — точная или диапазон NuGet).</summary>
    internal static (string Id, string? Version) ParseSpec(string spec)
    {
        var at = spec.IndexOf('@');
        if (at <= 0) return (spec.Trim(), null);
        var version = spec[(at + 1)..].Trim();
        return (spec[..at].Trim(), version.Length > 0 ? version : null);
    }

    internal static string RestoreProject(IEnumerable<(string Id, string? Version)> packages)
    {
        static string X(string s) => SecurityElement.Escape(s) ?? s;
        var sb = new StringBuilder();
        sb.Append("<Project Sdk=\"Microsoft.NET.Sdk\">\n");
        sb.Append("  <!-- c4gen: только чтобы скачать пакеты анализаторов в NuGet-кэш; не собирается. -->\n");
        sb.Append("  <PropertyGroup>\n");
        sb.Append("    <TargetFramework>netstandard2.0</TargetFramework>\n");
        sb.Append("    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n");
        sb.Append("    <NoWarn>$(NoWarn);NU1603;NU1701</NoWarn>\n");
        sb.Append("  </PropertyGroup>\n");
        sb.Append("  <ItemGroup>\n");
        foreach (var (id, version) in packages)
            sb.Append($"    <PackageReference Include=\"{X(id)}\" Version=\"{X(version ?? "*")}\" PrivateAssets=\"all\" />\n");
        sb.Append("  </ItemGroup>\n");
        sb.Append("</Project>\n");
        return sb.ToString();
    }

    /// <summary>project.assets.json → папки пакетов → DLL анализаторов C#.</summary>
    internal static List<AnalyzerPackage> FromAssets(string assetsJson, IReadOnlyList<string> ids, List<string> notes)
    {
        using var doc = JsonDocument.Parse(assetsJson);
        var root = doc.RootElement;
        var folders = new List<string>();
        if (root.TryGetProperty("packageFolders", out var pf) && pf.ValueKind == JsonValueKind.Object)
            folders.AddRange(pf.EnumerateObject().Select(p => p.Name));
        var libraries = new List<JsonProperty>();
        if (root.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Object)
            libraries.AddRange(libs.EnumerateObject());

        var result = new List<AnalyzerPackage>();
        foreach (var id in ids)
        {
            var library = libraries.FirstOrDefault(l => l.Name.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase));
            if (library.Value.ValueKind != JsonValueKind.Object)
            {
                notes.Add($"Проверка кода: пакет {id} не найден в восстановленных.");
                continue;
            }
            var version = library.Name[(id.Length + 1)..];
            var relative = library.Value.TryGetProperty("path", out var p) ? p.GetString() ?? "" : $"{id.ToLowerInvariant()}/{version.ToLowerInvariant()}";
            var packageDir = folders.Select(f => Path.Combine(f, relative.Replace('/', Path.DirectorySeparatorChar))).FirstOrDefault(Directory.Exists);
            if (packageDir is null)
            {
                notes.Add($"Проверка кода: папка пакета {id} {version} не найдена в NuGet-кэше.");
                continue;
            }
            var dlls = AnalyzerDlls(packageDir);
            if (dlls.Count == 0) notes.Add($"Проверка кода: в пакете {id} {version} нет анализаторов C#.");
            result.Add(new AnalyzerPackage(id, version, dlls));
        }
        return result;
    }

    /// <summary>
    /// DLL из analyzers/ пакета для C#: без папок vb/fs; если есть варианты roslynX.Y — только самый новый
    /// (SDK 10 поддерживает все), DLL вне таких папок — всегда.
    /// </summary>
    internal static List<string> AnalyzerDlls(string packageDir)
    {
        var analyzers = Path.Combine(packageDir, "analyzers");
        if (!Directory.Exists(analyzers)) return [];
        var all = Directory.EnumerateFiles(analyzers, "*.dll", SearchOption.AllDirectories)
            .Select(f => (File: f, Segments: Path.GetRelativePath(analyzers, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
            .Where(x => !x.Segments.Any(s => s.Equals("vb", StringComparison.OrdinalIgnoreCase) || s.Equals("fs", StringComparison.OrdinalIgnoreCase)))
            .Where(x => !x.Segments.Any(s => s.Equals("resources", StringComparison.OrdinalIgnoreCase)) && !x.File.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
            .ToList();

        static Version? RoslynOf(string[] segments) =>
            segments.Select(s => s.StartsWith("roslyn", StringComparison.OrdinalIgnoreCase) && Version.TryParse(s[6..], out var v) ? v : null)
                .FirstOrDefault(v => v is not null);

        var newest = all.Select(x => RoslynOf(x.Segments)).OfType<Version>().DefaultIfEmpty().Max();
        return all
            .Where(x => RoslynOf(x.Segments) is not { } v || v == newest)
            .Select(x => x.File)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ================================================================== вывод сборки

    /// <summary>Первые строки ошибок сборки (error CS…/MSB…/NU…), без повторов.</summary>
    internal static List<string> ErrorLines(params string[] texts) =>
        texts.SelectMany(t => t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(l => l.Contains(": error ", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList();

    private static string Relative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative.Replace('\\', '/');
    }
}
