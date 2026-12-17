using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Tools.C4Gen.Desktop.Services;

/// <summary>
/// Своя копия LikeC4 в %AppData%\c4gen\likec4: ставится один раз через npm и дальше не обновляется сама
/// (версия зафиксирована). Без npx — значит, без вопроса «Ok to proceed?», который вешал запуск,
/// и без скачивания при каждом старте. Запуск — напрямую `node &lt;bin&gt;`, без cmd.exe между нами и сервером.
/// </summary>
public static class LikeC4Runtime
{
    public static string Folder { get; } = Path.Combine(ProfileStore.Folder, "likec4");

    private static string PackageJson => Path.Combine(Folder, "node_modules", "likec4", "package.json");

    /// <summary>Установленная версия или null.</summary>
    public static string? InstalledVersion
    {
        get
        {
            try
            {
                if (!File.Exists(PackageJson)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(PackageJson));
                return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>JS-файл CLI из поля bin пакета likec4.</summary>
    public static string? BinScript
    {
        get
        {
            try
            {
                if (!File.Exists(PackageJson)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(PackageJson));
                if (!doc.RootElement.TryGetProperty("bin", out var bin)) return null;
                var relative = bin.ValueKind switch
                {
                    JsonValueKind.String => bin.GetString(),
                    JsonValueKind.Object when bin.TryGetProperty("likec4", out var b) => b.GetString(),
                    JsonValueKind.Object => bin.EnumerateObject().Select(p => p.Value.GetString()).FirstOrDefault(),
                    _ => null,
                };
                if (relative is null) return null;
                var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(PackageJson)!, relative));
                return File.Exists(full) ? full : null;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>Версия Node.js («v22.11.0») или null, если node не найден.</summary>
    public static async Task<string?> NodeVersionAsync(CancellationToken ct)
    {
        try
        {
            var (code, output) = await RunAsync("node", "--version", Folder, TimeSpan.FromSeconds(15), _ => { }, ct);
            return code == 0 ? output.Trim() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>npm install likec4@version в свою папку. Первый раз — около минуты.</summary>
    public static async Task InstallAsync(string version, Action<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        var manifest = Path.Combine(Folder, "package.json");
        if (!File.Exists(manifest))
            File.WriteAllText(manifest, "{ \"name\": \"c4gen-likec4\", \"private\": true }", new UTF8Encoding(false));
        var spec = string.IsNullOrWhiteSpace(version) ? "latest" : version.Trim();
        // npm — это npm.cmd, поэтому через cmd; stdin закрыт — никаких интерактивных вопросов
        var (code, _) = await RunAsync("cmd.exe", $"/c npm install likec4@{spec} --save-exact --no-audit --no-fund --loglevel=error",
            Folder, TimeSpan.FromMinutes(10), line => log("npm: " + line), ct);
        if (code != 0 || BinScript is null)
            throw new InvalidOperationException($"npm install likec4@{spec} завершился с кодом {code} — подробности в «Журнале».");
    }

    /// <summary>Свободный порт на localhost (ОС выдаёт сама).</summary>
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Короткий процесс до конца: код выхода и весь вывод; по тайм-ауту — kill дерева.</summary>
    public static async Task<(int Code, string Output)> RunAsync(string file, string args, string workDir, TimeSpan timeout, Action<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        var info = new ProcessStartInfo(file, args)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.Environment["NO_COLOR"] = "1";
        info.Environment["CI"] = "1";
        using var p = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить " + file);
        ProcessJob.Attach(p);
        p.StandardInput.Close();
        var output = new StringBuilder();
        void Line(string? data)
        {
            if (string.IsNullOrWhiteSpace(data)) return;
            var clean = LikeC4Server.StripAnsi(data);
            lock (output) output.AppendLine(clean);
            log(clean);
        }
        p.OutputDataReceived += (_, e) => Line(e.Data);
        p.ErrorDataReceived += (_, e) => Line(e.Data);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"{Path.GetFileName(file)} не завершился за {timeout.TotalMinutes:0} мин.");
        }
        lock (output) return (p.ExitCode, output.ToString());
    }
}
