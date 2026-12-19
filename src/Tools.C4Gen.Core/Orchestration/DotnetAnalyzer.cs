using System.Text.Json.Nodes;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Output;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Orchestration;

/// <summary>
/// Анализатор dotnet: солюшены, проекты (MSBuild), фронты, факты из кода и конфигов (события, HTTP, gRPC, шлюзы, OpenAPI,
/// ресурсы). Отдаёт факты, предложенные элементы и контракты (<see cref="FragmentBridge"/>); модель и правила — у оркестратора.
/// Запускается отдельным процессом c4gen-dotnet или в процессе оркестратора (режим InProcess — проверка протокола).
/// MSBuildLocator должен быть зарегистрирован хостом до первого вызова.
/// </summary>
/// <remarks>
/// Раздел конфига (analyzers.dotnet): inputs, configPath, outputDir, noCache, check, handedOver (источники, которые взяли
/// другие анализаторы: frontend — node). c4gen.json анализатор читает сам —
/// ему нужны настройки сканирования (sources, httpConfigTemplates, advanced.events…).
/// </remarks>
public sealed class DotnetAnalyzer : IAnalyzer
{
    private AnalyzerContext? context;

    public AnalyzerRef Info { get; } = new()
    {
        Id = FragmentBridge.AnalyzerId,
        Version = typeof(DotnetAnalyzer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
    };

    public Task InitializeAsync(AnalyzerContext context, CancellationToken ct)
    {
        this.context = context;
        return Task.CompletedTask;
    }

    /// <summary>Свой кэш фактов по хэшам проектов у анализатора уже есть — отпечаток всего входа не считаем.</summary>
    public Task<string?> FingerprintAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<Fragment> AnalyzeAsync(AnalyzeOptions options, IProgress<AnalyzerProgress> progress, CancellationToken ct)
    {
        var ctx = context ?? throw new InvalidOperationException("analyze до initialize");
        var config = ctx.Config;
        var inputs = config["inputs"] is JsonArray array
            ? array.Select(n => n?.GetValue<string>()).OfType<string>().ToList()
            : [ctx.Root];
        var engineOptions = new EngineOptions
        {
            Inputs = inputs.Count > 0 ? inputs : [ctx.Root],
            EnvironmentOverride = config["environment"]?.GetValue<string>(),
            ConfigPath = config["configPath"]?.GetValue<string>(),
            OutputDir = config["outputDir"]?.GetValue<string>(),
            NoCache = options.NoCache || config["noCache"]?.GetValue<bool>() == true,
            Check = config["check"]?.GetValue<bool>() == true,
            HandedOver = config["handedOver"] is JsonArray handed
                ? handed.Select(n => n?.GetValue<string>()).OfType<string>().ToList()
                : new List<string>(),
        };
        var engineProgress = new EngineProgressAdapter(progress);
        return Task.Run(() => Analyze(engineOptions, engineProgress, Info.Version, ct), ct);
    }

    /// <summary>Анализ и фрагмент — общий путь для процесса c4gen-dotnet и режима InProcess.</summary>
    public static Fragment Analyze(EngineOptions options, IProgress<EngineProgress>? progress, string version, CancellationToken ct)
    {
        var scan = C4GenEngine.Scan(options, progress, ct);
        // факты — до модели: ModelBuilder дописывает диагностику и уточняет виды проектов
        var facts = FragmentBridge.Capture(scan);
        // своя модель — только чтобы предложить элементы и привязать контракты; итоговую строит оркестратор
        var proposal = C4GenEngine.BuildModel(scan, progress);
        return FragmentBridge.Export(facts, proposal, version);
    }

    private sealed class EngineProgressAdapter(IProgress<AnalyzerProgress> target) : IProgress<EngineProgress>
    {
        public void Report(EngineProgress value) =>
            target.Report(new AnalyzerProgress(value.Stage.ToString().ToLowerInvariant(), value.Message, value.Current, value.Total));
    }
}
