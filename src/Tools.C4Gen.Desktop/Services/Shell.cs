using System.Diagnostics;
using System.IO;

namespace Tools.C4Gen.Desktop.Services;

/// <summary>Внешние программы: проводник, браузер, редактор, сервер предпросмотра LikeC4.</summary>
public static class Shell
{
    public static void OpenFolder(string path)
    {
        if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public static void OpenFile(string path)
    {
        if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>Файл на строке по шаблону команды ({file}, {line}); не вышло — просто открыть файл.</summary>
    public static void OpenInEditor(string template, string file, int line)
    {
        var command = template.Replace("{file}", file).Replace("{line}", Math.Max(line, 1).ToString());
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c {command}") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception)
        {
            OpenFile(file);
        }
    }

    /// <summary>Сервер LikeC4 в отдельном окне консоли (видно лог, закрывается вместе с ним).</summary>
    public static Process? StartLikeC4(string template, string dir) =>
        Process.Start(new ProcessStartInfo("cmd.exe", $"/k {template.Replace("{dir}", dir)}")
        {
            UseShellExecute = true,
            WorkingDirectory = dir,
        });
}
