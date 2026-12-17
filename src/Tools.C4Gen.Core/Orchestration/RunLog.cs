using System.Text.Json;
using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Orchestration;

/// <summary>Анализатор в последнем запуске генерации.</summary>
public sealed record AnalyzerRun(string Id, bool Enabled, string Reason, string Mode, int Units, int Elements, int Relations);

/// <summary>
/// Последний запуск генерации: кто участвовал и как (&lt;out&gt;/.c4gen/last-run.json). Вкладка «Анализаторы» берёт отсюда
/// время запуска, если фрагмента нет: проверка без записи (--check), готовый фрагмент из файла, прямой движок (legacy).
/// </summary>
public sealed class RunLog
{
    public List<SourceRun> Sources { get; set; } = [];
    public List<Model.GatewayRun> Gateways { get; set; } = [];
    public DateTime Time { get; set; }
    public List<AnalyzerRun> Analyzers { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public static string PathOf(string outDir) => Path.Combine(outDir, ".c4gen", "last-run.json");

    public static void Write(EngineResult result, bool throughAnalyzers)
    {
        var log = new RunLog
        {
            Time = DateTime.Now,
            Sources = result.Diagnostics.SourceRuns,
            Gateways = result.Diagnostics.GatewayRuns,
        };
        foreach (var a in result.Analyzers)
        {
            var dotnet = a.IsDotnet && a.Enabled;
            var mode = !a.Enabled ? "off"
                : a.IsDotnet ? throughAnalyzers ? "fragment" : "engine"
                : a.Settings?.Fragment is { Length: > 0 } ? "file" : "process";
            log.Analyzers.Add(new AnalyzerRun(a.Id, a.Enabled, a.Reason, mode,
                dotnet ? result.Projects.Count : 0,
                dotnet ? result.Model.AllElements().Count(e => e.Kind is "container" or "component" && !IsForeign(e, result)) : 0,
                dotnet && !throughAnalyzers ? result.Model.Relations.Count : 0));
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(result.OutputDir))!);
            File.WriteAllText(PathOf(result.OutputDir), JsonSerializer.Serialize(log, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // журнал — подсказка для Desktop, генерацию он не ломает
        }
    }

    public static RunLog? Read(string outDir)
    {
        try
        {
            return File.Exists(PathOf(outDir)) ? JsonSerializer.Deserialize<RunLog>(File.ReadAllText(PathOf(outDir)), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Элемент другого анализатора: его «солюшен» — id анализатора, а не солюшен .NET.</summary>
    private static bool IsForeign(Model.C4Element e, EngineResult result) =>
        e.OwningSolution is { } s && result.Analyzers.Any(a => !a.IsDotnet && string.Equals(a.Id, s, StringComparison.OrdinalIgnoreCase));
}
