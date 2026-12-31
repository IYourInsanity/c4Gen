using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tools.C4Gen.Desktop.Services;

/// <summary>
/// Клиент процесса «c4gen worker»: JSON-строки через stdin/stdout.
/// Процесс поднимается при первом запросе и переживает запуски (MSBuild/Roslyn прогреты);
/// упал — поднимется заново на следующем запросе.
/// </summary>
public sealed class WorkerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly Func<string?> workerPath;
    private readonly ConcurrentDictionary<string, Pending> pending = new();
    private readonly SemaphoreSlim startLock = new(1, 1);
    private Process? process;
    private StreamWriter? input;
    private int nextId;

    public event Action<string>? Log;

    private sealed record Pending(TaskCompletionSource<JsonObject> Completion, IProgress<WorkerProgress>? Progress);

    public WorkerClient(Func<string?> workerPath) => this.workerPath = workerPath;

    public async Task<GenerateResult> GenerateAsync(Profile profile, bool check, bool noCache, IProgress<WorkerProgress>? progress, CancellationToken ct)
    {
        var reply = await SendAsync(new JsonObject
        {
            ["cmd"] = "generate",
            ["inputs"] = new JsonArray(JsonValue.Create(profile.Root)),
            ["config"] = ConfigArg(profile),
            ["environment"] = profile.Environment,
            ["out"] = string.IsNullOrWhiteSpace(profile.OutputDir) ? null : profile.OutputDir,
            ["check"] = check,
            ["noCache"] = noCache,
        }, progress, ct);
        return reply.Deserialize<GenerateResult>(Json) ?? throw new InvalidOperationException("Пустой ответ worker.");
    }

    public async Task<ScaffoldResult> ScaffoldAsync(Profile profile, IProgress<WorkerProgress>? progress, CancellationToken ct)
    {
        var reply = await SendAsync(new JsonObject
        {
            ["cmd"] = "scaffold",
            ["inputs"] = new JsonArray(JsonValue.Create(profile.Root)),
            ["config"] = ConfigArg(profile),
            ["environment"] = profile.Environment,
        }, progress, ct);
        return reply.Deserialize<ScaffoldResult>(Json) ?? new ScaffoldResult();
    }

    public async Task<string> ExplainAsync(Profile profile, string reference, CancellationToken ct)
    {
        var reply = await SendAsync(new JsonObject
        {
            ["cmd"] = "explain",
            ["ref"] = reference,
            ["inputs"] = new JsonArray(JsonValue.Create(profile.Root)),
            ["config"] = ConfigArg(profile),
            ["environment"] = profile.Environment,
        }, null, ct);
        return reply["text"]?.GetValue<string>() ?? "";
    }

    public async Task<SnapshotsReply> SnapshotsAsync(Profile profile, string? setBase = null)
    {
        var request = ProfileRequest(setBase is null ? "snapshots" : "setbase", profile);
        if (setBase is not null) request["snapshot"] = setBase;
        var reply = await SendAsync(request, null, CancellationToken.None);
        return reply.Deserialize<SnapshotsReply>(Json) ?? new SnapshotsReply();
    }

    public async Task<DiffReply> DiffAsync(Profile profile, string from, string to)
    {
        var request = ProfileRequest("diff", profile);
        request["from"] = from;
        request["to"] = to;
        var reply = await SendAsync(request, null, CancellationToken.None);
        return reply.Deserialize<DiffReply>(Json) ?? new DiffReply();
    }

    /// <summary>Полный анализ качества (packages — с проверкой пакетов: медленно, нужна сеть).</summary>
    /// <param name="code">Перед отчётом проверить код сторонними анализаторами (dotnet build с Sonar — минуты).</param>
    public async Task<QualityReply> AnalyzeAsync(Profile profile, bool packages, IProgress<WorkerProgress>? progress, CancellationToken ct,
        bool code = false)
    {
        var request = ProfileRequest("analyze", profile);
        request["packages"] = packages;
        if (code) request["code"] = true;
        var reply = await SendAsync(request, progress, ct);
        return reply.Deserialize<QualityReply>(Json) ?? new QualityReply();
    }

    /// <summary>Принять находки как базовую линию (null — сбросить базу).</summary>
    /// <param name="unavailableSources">Внешние источники SARIF без отчётов в этот раз — их записи в базе сохраняются.</param>
    public async Task<int> AcceptQualityAsync(Profile profile, IEnumerable<FindingDto>? findings, bool packagesAudited,
        IEnumerable<string>? unavailableSources = null)
    {
        var request = ProfileRequest(findings is null ? "clearquality" : "acceptquality", profile);
        if (findings is not null)
        {
            request["entries"] = new JsonArray(findings
                .Select(f =>
                {
                    var entry = new JsonObject { ["fingerprint"] = f.Fingerprint, ["ruleId"] = f.RuleId, ["subject"] = f.Subject };
                    if (f.Source is not null) entry["source"] = f.Source;
                    return (JsonNode?)entry;
                })
                .ToArray());
            request["packagesAudited"] = packagesAudited;
            if (unavailableSources is not null)
                request["unavailableSources"] = new JsonArray(unavailableSources.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        }
        var reply = await SendAsync(request, null, CancellationToken.None);
        return reply["count"]?.GetValue<int>() ?? 0;
    }

    /// <summary>Черновик передаётся worker без промежуточного сохранения.</summary>
    public async Task<RulesReply> RulesTestAsync(Profile profile, string? file, string code, bool all,
        string? structureFile, string? structureText,
        IProgress<WorkerProgress>? progress, CancellationToken ct)
    {
        var request = ProfileRequest("rules", profile);
        request["mode"] = "preview";
        request["file"] = file;
        request["code"] = code;
        request["all"] = all;
        if (!all && structureFile is not null)
        {
            request["structureFile"] = structureFile;
            request["structureText"] = structureText;
        }
        var reply = await SendAsync(request, progress, ct);
        return reply.Deserialize<RulesReply>(Json) ?? new RulesReply();
    }

    /// <summary>Шаблоны кода: list — активные шаблоны, plan — путь и текст без записи, write — создать новый файл.</summary>
    public async Task<TemplateReply> TemplateAsync(Profile profile, string mode, string? name, IReadOnlyDictionary<string, string>? values, CancellationToken ct)
    {
        var request = ProfileRequest("template", profile);
        request["inputs"] = new JsonArray(JsonValue.Create(profile.RootDirectory));
        request["mode"] = mode;
        request["name"] = name;
        if (values is not null) request["values"] = new JsonObject(values.Select(v => KeyValuePair.Create(v.Key, (JsonNode?)JsonValue.Create(v.Value))));
        var reply = await SendAsync(request, null, ct);
        return reply.Deserialize<TemplateReply>(Json) ?? new TemplateReply();
    }

    /// <summary>Режим сборки для worker: null — движок v2, «process» — через анализатор c4gen-dotnet.</summary>
    public static string? Analyzers { get; set; }

    private static JsonObject ProfileRequest(string cmd, Profile profile) => new()
    {
        ["cmd"] = cmd,
        ["analyzers"] = Analyzers,
        ["inputs"] = new JsonArray(JsonValue.Create(profile.Root)),
        ["config"] = ConfigArg(profile),
        ["environment"] = profile.Environment,
        ["out"] = string.IsNullOrWhiteSpace(profile.OutputDir) ? null : profile.OutputDir,
    };

    /// <summary>Конфиг передаём, только если файл есть: иначе worker возьмёт умолчания.</summary>
    private static string? ConfigArg(Profile profile) => File.Exists(profile.EffectiveConfigPath) ? profile.EffectiveConfigPath : null;

    private async Task<JsonObject> SendAsync(JsonObject request, IProgress<WorkerProgress>? progress, CancellationToken ct)
    {
        await EnsureStartedAsync();
        var id = Interlocked.Increment(ref nextId).ToString();
        request["id"] = id;
        var entry = new Pending(new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously), progress);
        pending[id] = entry;

        await using var registration = ct.Register(() => _ = WriteAsync(new JsonObject { ["cmd"] = "cancel", ["target"] = id }));
        await WriteAsync(request);
        return await entry.Completion.Task;
    }

    private async Task WriteAsync(JsonObject message)
    {
        var writer = input;
        if (writer is null) return;
        var line = message.ToJsonString();
        try
        {
            await writer.WriteLineAsync(line);
            await writer.FlushAsync();
        }
        catch (IOException ex)
        {
            Log?.Invoke("worker: " + ex.Message);
        }
    }

    private async Task EnsureStartedAsync()
    {
        await startLock.WaitAsync();
        try
        {
            if (process is { HasExited: false }) return;

            var (file, args) = ResolveWorker();
            var info = new ProcessStartInfo(file)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                StandardInputEncoding = new UTF8Encoding(false),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            info.ArgumentList.Add("worker");

            Log?.Invoke($"запуск worker: {file} {string.Join(' ', info.ArgumentList)}");
            process = Process.Start(info) ?? throw new InvalidOperationException($"Не удалось запустить {file}");
            input = process.StandardInput;
            input.AutoFlush = false;
            var started = process;
            _ = Task.Run(() => ReadLoopAsync(started));
            _ = Task.Run(async () =>
            {
                while (await started.StandardError.ReadLineAsync() is { } line) Log?.Invoke("worker stderr: " + line);
            });
        }
        finally
        {
            startLock.Release();
        }
    }

    /// <summary>Настройки → папка worker рядом с приложением → c4gen из PATH (dotnet tool).</summary>
    private (string File, string[] Args) ResolveWorker()
    {
        var configured = workerPath();
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? ("dotnet", new[] { configured }) : (configured, Array.Empty<string>());

        var bundled = Path.Combine(AppContext.BaseDirectory, "worker", "c4gen.exe");
        if (File.Exists(bundled)) return (bundled, Array.Empty<string>());
        var bundledDll = Path.Combine(AppContext.BaseDirectory, "worker", "c4gen.dll");
        if (File.Exists(bundledDll)) return ("dotnet", new[] { bundledDll });
        return ("c4gen", Array.Empty<string>());
    }

    private async Task ReadLoopAsync(Process proc)
    {
        try
        {
            while (await proc.StandardOutput.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? message;
                try
                {
                    message = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    Log?.Invoke("worker: " + line);
                    continue;
                }
                if (message is null) continue;
                Dispatch(message);
            }
        }
        finally
        {
            // процесс завершился — все ожидания падают с понятной ошибкой
            foreach (var (id, entry) in pending)
                if (pending.TryRemove(id, out _)) entry.Completion.TrySetException(new InvalidOperationException("Процесс c4gen worker завершился. Подробности — в журнале."));
        }
    }

    private void Dispatch(JsonObject message)
    {
        var type = message["type"]?.GetValue<string>() ?? "";
        var id = message["id"]?.GetValue<string>();
        if (type == "ready")
        {
            Log?.Invoke($"worker готов (версия {message["version"]?.GetValue<string>()})");
            return;
        }
        if (id is null || !pending.TryGetValue(id, out var entry)) return;

        switch (type)
        {
            case "progress":
                entry.Progress?.Report(message.Deserialize<WorkerProgress>(Json)!);
                break;
            case "error":
                pending.TryRemove(id, out _);
                Log?.Invoke(message["detail"]?.GetValue<string>() ?? "");
                entry.Completion.TrySetException(new InvalidOperationException(message["message"]?.GetValue<string>() ?? "Ошибка worker"));
                break;
            case "cancelled":
                pending.TryRemove(id, out _);
                entry.Completion.TrySetCanceled();
                break;
            default:
                pending.TryRemove(id, out _);
                entry.Completion.TrySetResult(message);
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (process is { HasExited: false } proc)
        {
            await WriteAsync(new JsonObject { ["cmd"] = "exit" });
            if (!proc.WaitForExit(2000)) proc.Kill(entireProcessTree: true);
        }
        process?.Dispose();
    }
}
