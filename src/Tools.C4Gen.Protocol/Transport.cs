using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tools.C4Gen.Protocol;

/// <summary>Что получает анализатор при initialize: корень, свой раздел конфига analyzers.&lt;id&gt;, папку кэша.</summary>
public sealed record AnalyzerContext(string Root, JsonObject Config, string? CacheDir = null, string Protocol = Fragment.CurrentProtocol);

public sealed record AnalyzeOptions(bool NoCache = false);

public sealed record AnalyzerProgress(string Stage, string Message, int Done = 0, int Total = 0);

/// <summary>
/// Анализатор экосистемы. Реализация на .NET подключает Tools.C4Gen.Protocol и вызывает
/// <see cref="AnalyzerHost.RunAsync"/> из Main — транспорт stdio и файловый режим уже готовы.
/// Анализатор на другом языке реализует тот же протокол сам (docs/protocol/README.md, раздел 3).
/// </summary>
public interface IAnalyzer
{
    AnalyzerRef Info { get; }
    Task InitializeAsync(AnalyzerContext context, CancellationToken ct);
    /// <summary>Отпечаток входа без анализа (хэши манифестов, исходников, конфига). null — не умеет, анализировать всегда.</summary>
    Task<string?> FingerprintAsync(CancellationToken ct);
    Task<Fragment> AnalyzeAsync(AnalyzeOptions options, IProgress<AnalyzerProgress> progress, CancellationToken ct);
}

/// <summary>
/// Сторона анализатора: `--stdio` — JSON-строки с оркестратором; `analyze --root . --config cfg.json --out f.json` — файловый режим
/// для отладки и CI. Журнал — в stderr (stdout занят протоколом).
/// </summary>
public static class AnalyzerHost
{
    /// <summary>Фрагмент больше этого — файлом в папке кэша, а не строкой в stdout.</summary>
    public const int InlineLimit = 1_000_000;

    public static async Task<int> RunAsync(IAnalyzer analyzer, string[] args)
    {
        if (args.Contains("--stdio")) return await RunStdioAsync(analyzer, Console.OpenStandardInput(), Console.OpenStandardOutput());
        if (args.Length > 0 && args[0] == "analyze") return await RunFileModeAsync(analyzer, args[1..]);
        await Console.Error.WriteLineAsync(
            $"{analyzer.Info.Id} {analyzer.Info.Version} — анализатор c4gen (протокол {Fragment.CurrentProtocol})\n" +
            "  --stdio                                   режим для оркестратора\n" +
            "  analyze --root <папка> [--config раздел.json] [--out фрагмент.json] [--cache <папка>] [--no-cache]");
        return 2;
    }

    // ================================================================== файловый режим

    private static async Task<int> RunFileModeAsync(IAnalyzer analyzer, string[] args)
    {
        string root = Directory.GetCurrentDirectory(), output = $"{analyzer.Info.Id}.fragment.json";
        string? configPath = null, cache = null;
        var noCache = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length: root = Path.GetFullPath(args[++i]); break;
                case "--config" when i + 1 < args.Length: configPath = args[++i]; break;
                case "--out" when i + 1 < args.Length: output = args[++i]; break;
                case "--cache" when i + 1 < args.Length: cache = args[++i]; break;
                case "--no-cache": noCache = true; break;
                default:
                    await Console.Error.WriteLineAsync($"Неизвестный параметр: {args[i]}");
                    return 2;
            }
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        try
        {
            var config = configPath is null ? new JsonObject() : JsonNode.Parse(await File.ReadAllTextAsync(configPath, cts.Token))?.AsObject() ?? new JsonObject();
            await analyzer.InitializeAsync(new AnalyzerContext(root, config, cache), cts.Token);
            var progress = new Progress<AnalyzerProgress>(p => Console.Error.WriteLine($"[{p.Stage}] {p.Message}"));
            var fragment = await analyzer.AnalyzeAsync(new AnalyzeOptions(noCache), progress, cts.Token);
            fragment.Analyzer = analyzer.Info;
            fragment.Fingerprint ??= await analyzer.FingerprintAsync(cts.Token);
            ProtocolJson.WriteFile(output, fragment);
            var issues = FragmentValidator.Validate(fragment);
            foreach (var issue in issues) await Console.Error.WriteLineAsync(issue.ToString());
            await Console.Error.WriteLineAsync($"Фрагмент: {Path.GetFullPath(output)} — элементов {fragment.Elements.Count}, связей {fragment.Relations.Count}, " +
                                               $"предоставляет {fragment.Provides.Count}, требует {fragment.Requires.Count}");
            return issues.Any(i => i.IsError) ? 1 : 0;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception ex) when (ex is IOException or JsonException or ProtocolException or InvalidOperationException)
        {
            await Console.Error.WriteLineAsync("Ошибка: " + ex.Message);
            return 1;
        }
    }

    // ================================================================== stdio

    /// <summary>Цикл сообщений. Потоки — параметрами, чтобы тесты гоняли протокол без процессов.</summary>
    public static async Task<int> RunStdioAsync(IAnalyzer analyzer, Stream input, Stream output)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var writeLock = new SemaphoreSlim(1, 1);
        var running = new ConcurrentDictionary<string, CancellationTokenSource>();
        var tasks = new List<Task>();
        string? cacheDir = null;

        async Task Send(JsonObject message)
        {
            var line = message.ToJsonString(ProtocolJson.Compact);
            await writeLock.WaitAsync();
            try
            {
                await writer.WriteLineAsync(line);
            }
            finally
            {
                writeLock.Release();
            }
        }

        while (await reader.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject request;
            try
            {
                request = JsonNode.Parse(line)?.AsObject() ?? throw new JsonException("пустое сообщение");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                await Send(Error(null, "Не JSON: " + ex.Message, fatal: false));
                continue;
            }
            var id = request["id"]?.GetValue<string>() ?? "";
            var cmd = request["cmd"]?.GetValue<string>() ?? "";

            switch (cmd)
            {
                case "initialize":
                {
                    var protocol = request["protocol"]?.GetValue<string>() ?? Fragment.CurrentProtocol;
                    if (protocol != Fragment.CurrentProtocol)
                    {
                        await Send(Error(id, $"Протокол {protocol} не поддерживается (умею {Fragment.CurrentProtocol}).", fatal: true));
                        return 1;
                    }
                    cacheDir = request["cacheDir"]?.GetValue<string>();
                    var context = new AnalyzerContext(
                        request["root"]?.GetValue<string>() ?? Directory.GetCurrentDirectory(),
                        request["config"] is JsonObject config ? (JsonObject)config.DeepClone() : new JsonObject(),
                        cacheDir,
                        protocol);
                    try
                    {
                        await analyzer.InitializeAsync(context, CancellationToken.None);
                        await Send(new JsonObject
                        {
                            ["id"] = id,
                            ["type"] = "initialized",
                            ["protocol"] = Fragment.CurrentProtocol,
                            ["analyzer"] = new JsonObject { ["id"] = analyzer.Info.Id, ["version"] = analyzer.Info.Version },
                        });
                    }
                    catch (Exception ex)
                    {
                        await Send(Error(id, ex.Message, fatal: true));
                    }
                    break;
                }
                case "fingerprint":
                    try
                    {
                        await Send(new JsonObject { ["id"] = id, ["type"] = "fingerprint", ["value"] = await analyzer.FingerprintAsync(CancellationToken.None) });
                    }
                    catch (Exception ex)
                    {
                        await Send(Error(id, ex.Message, fatal: false));
                    }
                    break;
                case "analyze":
                {
                    var cts = new CancellationTokenSource();
                    running[id] = cts;
                    var noCache = request["noCache"]?.GetValue<bool>() == true;
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            var progress = new SyncProgress(p => _ = Send(new JsonObject
                            {
                                ["id"] = id,
                                ["type"] = "progress",
                                ["stage"] = p.Stage,
                                ["message"] = p.Message,
                                ["done"] = p.Done,
                                ["total"] = p.Total,
                            }));
                            var fragment = await analyzer.AnalyzeAsync(new AnalyzeOptions(noCache), progress, cts.Token);
                            fragment.Analyzer = analyzer.Info;
                            await Send(FragmentMessage(id, fragment, cacheDir, analyzer.Info.Id));
                        }
                        catch (OperationCanceledException)
                        {
                            await Send(new JsonObject { ["id"] = id, ["type"] = "cancelled" });
                        }
                        catch (Exception ex)
                        {
                            await Send(Error(id, ex.Message, fatal: false));
                        }
                        finally
                        {
                            running.TryRemove(id, out _);
                            cts.Dispose();
                        }
                    }));
                    break;
                }
                case "cancel":
                    if (request["target"]?.GetValue<string>() is { } target && running.TryGetValue(target, out var toCancel)) toCancel.Cancel();
                    break;
                case "shutdown":
                    foreach (var cts in running.Values) cts.Cancel();
                    await Task.WhenAll(tasks);
                    return 0;
                default:
                    await Send(Error(id, $"Неизвестная команда «{cmd}».", fatal: false));
                    break;
            }
        }
        // stdin закрыт — оркестратор ушёл
        foreach (var cts in running.Values) cts.Cancel();
        await Task.WhenAll(tasks);
        return 0;
    }

    private static JsonObject FragmentMessage(string id, Fragment fragment, string? cacheDir, string analyzerId)
    {
        var json = ProtocolJson.Write(fragment, indented: false);
        if (json.Length <= InlineLimit || cacheDir is null)
            return new JsonObject { ["id"] = id, ["type"] = "fragment", ["fragment"] = JsonNode.Parse(json) };
        Directory.CreateDirectory(cacheDir);
        var path = Path.Combine(cacheDir, $"{analyzerId}.fragment.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return new JsonObject { ["id"] = id, ["type"] = "fragment", ["path"] = path };
    }

    private static JsonObject Error(string? id, string message, bool fatal) =>
        new() { ["id"] = id, ["type"] = "error", ["message"] = message, ["fatal"] = fatal };

    /// <summary>Progress&lt;T&gt; шлёт в SynchronizationContext — в консольном процессе это пул; здесь просто вызов.</summary>
    private sealed class SyncProgress(Action<AnalyzerProgress> report) : IProgress<AnalyzerProgress>
    {
        public void Report(AnalyzerProgress value) => report(value);
    }
}

/// <summary>
/// Сторона оркестратора: запуск анализатора по манифесту и разговор с ним.
/// stderr анализатора — в журнал; отмена — команда cancel, затем (если не ответил) kill всего дерева процессов.
/// </summary>
public sealed class AnalyzerProcess : IAsyncDisposable
{
    private readonly Process process;
    private readonly StreamWriter input;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> pending = new();
    private readonly ConcurrentDictionary<string, IProgress<AnalyzerProgress>> progress = new();
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly Task readLoop;
    private int nextId;

    public AnalyzerManifest Manifest { get; }

    private AnalyzerProcess(AnalyzerManifest manifest, Process process, Action<string>? log)
    {
        Manifest = manifest;
        this.process = process;
        input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) log?.Invoke($"{manifest.Id}: {e.Data}");
        };
        process.BeginErrorReadLine();
        readLoop = Task.Run(ReadLoopAsync);
    }

    /// <summary>Запуск по manifest.command: первый элемент — путь относительно папки манифеста (.dll — через dotnet).</summary>
    public static AnalyzerProcess Start(AnalyzerManifest manifest, string workingDirectory, Action<string>? log = null)
    {
        if (manifest.Command.Count == 0) throw new ProtocolException($"Анализатор {manifest.Id}: в манифесте нет command.");
        var executable = manifest.Command[0];
        if (manifest.Directory is not null && !Path.IsPathRooted(executable))
        {
            var local = Path.Combine(manifest.Directory, executable);
            if (File.Exists(local)) executable = local;
        }
        var args = manifest.Command.Skip(1).ToList();
        if (executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            args.Insert(0, executable);
            executable = "dotnet";
        }
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["NO_COLOR"] = "1";
        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ProtocolException($"Анализатор {manifest.Id}: не удалось запустить {executable}: {ex.Message}", ex);
        }
        return new AnalyzerProcess(manifest, process ?? throw new ProtocolException($"Анализатор {manifest.Id} не запустился."), log);
    }

    public async Task InitializeAsync(AnalyzerContext context, CancellationToken ct)
    {
        var reply = await RequestAsync(new JsonObject
        {
            ["cmd"] = "initialize",
            ["protocol"] = context.Protocol,
            ["root"] = context.Root,
            ["config"] = context.Config.DeepClone(),
            ["cacheDir"] = context.CacheDir,
        }, null, ct);
        var version = reply["protocol"]?.GetValue<string>();
        if (version != Fragment.CurrentProtocol)
            throw new ProtocolException($"Анализатор {Manifest.Id} ответил протоколом {version}, нужен {Fragment.CurrentProtocol}.");
    }

    public async Task<string?> FingerprintAsync(CancellationToken ct)
    {
        var reply = await RequestAsync(new JsonObject { ["cmd"] = "fingerprint" }, null, ct);
        return reply["value"]?.GetValue<string>();
    }

    public async Task<Fragment> AnalyzeAsync(AnalyzeOptions options, IProgress<AnalyzerProgress>? report, CancellationToken ct)
    {
        var reply = await RequestAsync(new JsonObject { ["cmd"] = "analyze", ["noCache"] = options.NoCache }, report, ct);
        if (reply["type"]?.GetValue<string>() == "cancelled") throw new OperationCanceledException(ct);
        if (reply["path"]?.GetValue<string>() is { } path) return ProtocolJson.ReadFragmentFile(path);
        if (reply["fragment"] is JsonObject inline) return ProtocolJson.ReadFragment(inline.ToJsonString());
        throw new ProtocolException($"Анализатор {Manifest.Id}: ответ fragment без fragment и path.");
    }

    private async Task<JsonObject> RequestAsync(JsonObject request, IProgress<AnalyzerProgress>? report, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextId).ToString();
        request["id"] = id;
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        if (report is not null) progress[id] = report;
        await WriteAsync(request);
        await using var registration = ct.Register(() => _ = WriteAsync(new JsonObject { ["cmd"] = "cancel", ["target"] = id }));
        try
        {
            return await tcs.Task;
        }
        finally
        {
            pending.TryRemove(id, out _);
            progress.TryRemove(id, out _);
        }
    }

    private async Task WriteAsync(JsonObject message)
    {
        await writeLock.WaitAsync();
        try
        {
            if (!process.HasExited) await input.WriteLineAsync(message.ToJsonString(ProtocolJson.Compact));
        }
        catch (IOException)
        {
            // анализатор уже закрыл stdin — ответ придёт ошибкой из ReadLoop
        }
        finally
        {
            writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        var reader = process.StandardOutput;
        while (await reader.ReadLineAsync() is { } line)
        {
            JsonObject message;
            try
            {
                message = JsonNode.Parse(line)?.AsObject() ?? new JsonObject();
            }
            catch (JsonException)
            {
                continue; // посторонний вывод в stdout — анализатор должен писать журнал в stderr
            }
            var id = message["id"]?.GetValue<string>();
            var type = message["type"]?.GetValue<string>();
            if (id is null) continue;
            if (type == "progress")
            {
                if (progress.TryGetValue(id, out var report))
                    report.Report(new AnalyzerProgress(
                        message["stage"]?.GetValue<string>() ?? "",
                        message["message"]?.GetValue<string>() ?? "",
                        message["done"]?.GetValue<int>() ?? 0,
                        message["total"]?.GetValue<int>() ?? 0));
                continue;
            }
            if (!pending.TryGetValue(id, out var tcs)) continue;
            if (type == "error") tcs.TrySetException(new ProtocolException($"Анализатор {Manifest.Id}: {message["message"]?.GetValue<string>()}"));
            else tcs.TrySetResult(message);
        }
        // процесс закрыл stdout — все ожидающие запросы завершаются ошибкой
        var code = process.WaitForExit(2000) ? process.ExitCode : -1;
        foreach (var tcs in pending.Values)
            tcs.TrySetException(new ProtocolException($"Анализатор {Manifest.Id} завершился (код {code}) до ответа."));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await WriteAsync(new JsonObject { ["cmd"] = "shutdown" });
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }
        await readLoop.ConfigureAwait(false);
        input.Dispose();
        process.Dispose();
        writeLock.Dispose();
    }
}
