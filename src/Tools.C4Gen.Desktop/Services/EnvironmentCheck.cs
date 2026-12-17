using System.Diagnostics;

namespace Tools.C4Gen.Desktop.Services;

/// <summary>Что нужно c4gen на машине: .NET SDK (MSBuild для анализа) и Node.js (сервер LikeC4).</summary>
public static class EnvironmentCheck
{
    public sealed record Tool(bool Found, string Detail);

    /// <summary>.NET SDK 10+ — `dotnet --list-sdks`.</summary>
    public static async Task<Tool> DotnetSdkAsync()
    {
        var output = await RunAsync("dotnet", "--list-sdks");
        if (output is null) return new Tool(false, "dotnet не найден — установите .NET 10 SDK: https://dot.net");
        var versions = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ')[0])
            .Where(v => Version.TryParse(v.Split('-')[0], out var parsed) && parsed.Major >= 10)
            .ToList();
        return versions.Count > 0
            ? new Tool(true, "Найден: " + versions[^1])
            : new Tool(false, "Нет SDK 10 или новее — установите .NET 10 SDK: https://dot.net");
    }

    /// <summary>Node.js — для вкладки «Схема» (свой LikeC4).</summary>
    public static async Task<Tool> NodeAsync()
    {
        var output = await RunAsync("node", "--version");
        return output is null
            ? new Tool(false, "Node.js не найден — нужен для предпросмотра LikeC4: https://nodejs.org")
            : new Tool(true, "Node.js " + output.Trim());
    }

    private static async Task<string?> RunAsync(string file, string args)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null) return null;
            var output = await process.StandardOutput.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
    }
}
