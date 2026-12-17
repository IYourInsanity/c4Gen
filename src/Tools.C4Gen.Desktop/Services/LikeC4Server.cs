using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Desktop.Services;

public sealed record LikeC4View(string Id, string Title)
{
    /// <summary>«LeaseCore / 2-containers / Контейнеры» → глубина 2, подпись — последний сегмент.</summary>
    public int Depth => Title.Split(" / ").Length - 1;
    public string Label => new string(' ', Depth * 4) + Title.Split(" / ")[^1];
}

/// <summary>Что запускать: свой LikeC4 (node + bin) или команда пользователя (через cmd).</summary>
public sealed record LikeC4Launch(string FileName, string Arguments, string WorkingDirectory);

/// <summary>
/// Живой сервер LikeC4 (`likec4 start`) без окна консоли.
/// Адрес берётся из вывода сервера (Vite может уйти на другой порт), процесс привязан к Job Object —
/// после закрытия приложения ничего не остаётся. Каждый этап ограничен по времени.
/// </summary>
public sealed partial class LikeC4Server : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private Process? process;
    private TaskCompletionSource<Uri>? urlFound;
    private readonly StringBuilder tail = new();

    public event Action<string>? Log;
    public event Action<int>? Exited;
    public string? Directory { get; private set; }
    public Uri? Url { get; private set; }
    public bool IsRunning => process is { HasExited: false };

    public void Start(LikeC4Launch launch, string modelDir)
    {
        Stop();
        lock (tail) tail.Clear();
        var info = new ProcessStartInfo(launch.FileName, launch.Arguments)
        {
            WorkingDirectory = launch.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.Environment["NO_COLOR"] = "1";
        info.Environment["FORCE_COLOR"] = "0";
        // ни npx, ни сам сервер не должны ничего спрашивать: stdin сразу закрыт
        info.Environment["npm_config_yes"] = "true";
        urlFound = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить LikeC4.");
        ProcessJob.Attach(p);
        p.EnableRaisingEvents = true;
        p.StandardInput.Close();
        process = p;
        Directory = modelDir;
        Url = null;
        Log?.Invoke($"LikeC4: {launch.FileName} {launch.Arguments}");
        p.OutputDataReceived += (_, e) => OnLine(e.Data);
        p.ErrorDataReceived += (_, e) => OnLine(e.Data);
        p.Exited += (_, _) =>
        {
            var code = SafeExitCode(p);
            urlFound?.TrySetException(new InvalidOperationException($"LikeC4 завершился (код {code}). {LastLines()}"));
            if (ReferenceEquals(process, p)) Exited?.Invoke(code);
        };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
    }

    private void OnLine(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return;
        var line = StripAnsi(data);
        lock (tail)
        {
            tail.AppendLine(line);
            if (tail.Length > 4000) tail.Remove(0, tail.Length - 4000);
        }
        Log?.Invoke("likec4: " + line);
        if (UrlPattern().Match(line) is { Success: true } m && Uri.TryCreate(m.Value.TrimEnd('/', '.', ',') + "/", UriKind.Absolute, out var uri))
            urlFound?.TrySetResult(uri);
        else if (line.Contains("Ok to proceed", StringComparison.OrdinalIgnoreCase))
            urlFound?.TrySetException(new InvalidOperationException("npx ждёт подтверждения установки — добавьте --yes в свою команду или очистите поле, чтобы c4gen использовал свой LikeC4."));
    }

    /// <summary>
    /// Этап 1 — сервер напечатал адрес (≤ startTimeout). Этап 2 — адрес отвечает по HTTP (≤ 60 с).
    /// Ошибка этапа — исключение с понятным текстом (и хвостом вывода сервера).
    /// </summary>
    public async Task<Uri> WaitReadyAsync(TimeSpan startTimeout, CancellationToken ct)
    {
        var found = urlFound ?? throw new InvalidOperationException("Сервер не запущен.");
        var winner = await Task.WhenAny(found.Task, Task.Delay(startTimeout, ct));
        ct.ThrowIfCancellationRequested();
        if (winner != found.Task)
            throw new TimeoutException($"Сервер не сообщил адрес за {startTimeout.TotalSeconds:0} с. {LastLines()}");
        var url = await found.Task;
        Url = url;

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (!IsRunning) throw new InvalidOperationException($"LikeC4 завершился. {LastLines()}");
            if (await RespondsAsync(url, ct)) return url;
            await Task.Delay(500, ct);
        }
        throw new TimeoutException($"{url} не отвечает 60 с.");
    }

    public static async Task<bool> RespondsAsync(Uri url, CancellationToken ct)
    {
        try
        {
            using var response = await Http.GetAsync(url, ct);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public void Stop()
    {
        var p = process;
        process = null;
        if (p is not null)
        {
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
            p.Dispose();
        }
        urlFound?.TrySetCanceled();
        urlFound = null;
        Directory = null;
        Url = null;
    }

    public void Dispose() => Stop();

    private string LastLines()
    {
        lock (tail)
        {
            var lines = tail.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? "" : "Последние строки: " + string.Join(" · ", lines.TakeLast(3));
        }
    }

    private static int SafeExitCode(Process p)
    {
        try
        {
            return p.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    public static string StripAnsi(string text) => AnsiPattern().Replace(text, "");

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiPattern();

    [GeneratedRegex(@"https?://(?:localhost|127\.0\.0\.1|\[::1\]):\d+/?[^\s]*", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\bview\s+([A-Za-z_][\w-]*)(?:\s+of\s+[\w.]+)?\s*\{", RegexOptions.Multiline)]
    private static partial Regex ViewPattern();

    [GeneratedRegex(@"\btitle\s+'((?:\\'|[^'])*)'")]
    private static partial Regex TitlePattern();

    /// <summary>Вью из .c4 модели (сгенерированные и manual/): id и заголовок (по нему строится дерево).</summary>
    public static List<LikeC4View> ReadViews(string outDir)
    {
        var result = new List<LikeC4View>();
        if (!System.IO.Directory.Exists(outDir)) return result;
        foreach (var file in System.IO.Directory.EnumerateFiles(outDir, "*.c4", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + ".c4gen" + Path.DirectorySeparatorChar)) continue;
            var text = File.ReadAllText(file);
            foreach (Match match in ViewPattern().Matches(text))
            {
                var body = text.Substring(match.Index + match.Length, Math.Min(400, text.Length - match.Index - match.Length));
                var title = TitlePattern().Match(body) is { Success: true } t ? t.Groups[1].Value.Replace("\\'", "'") : match.Groups[1].Value;
                result.Add(new LikeC4View(match.Groups[1].Value, title));
            }
        }
        return result.GroupBy(v => v.Id).Select(g => g.First()).OrderBy(v => v.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Отпечаток модели: размеры и время изменения .c4. Пока сервер пересобирает модель после генерации,
    /// ждём, чтобы отпечаток перестал меняться — иначе страница грузится посреди пересборки (белый экран).
    /// </summary>
    public static string Fingerprint(string outDir)
    {
        if (!System.IO.Directory.Exists(outDir)) return "";
        var sb = new StringBuilder();
        foreach (var file in System.IO.Directory.EnumerateFiles(outDir, "*.c4", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            sb.Append(file).Append(info.Length).Append(info.LastWriteTimeUtc.Ticks).Append(';');
        }
        return sb.ToString();
    }
}
