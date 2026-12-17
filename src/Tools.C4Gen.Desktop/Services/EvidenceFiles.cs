using System.IO;
using System.IO.Compression;

namespace Tools.C4Gen.Desktop.Services;

/// <summary>
/// Файл из доказательства или находки → путь, который можно открыть в редакторе.
/// Моды Factorio бывают zip-архивами («mods/x_1.0.zip/x_1.0/control.lua»): такой файл извлекается во временную папку (только для чтения).
/// </summary>
public static class EvidenceFiles
{
    public static string? Resolve(string full)
    {
        if (File.Exists(full)) return full;
        var normalized = full.Replace('\\', '/');
        var zipEnd = normalized.IndexOf(".zip/", StringComparison.OrdinalIgnoreCase);
        if (zipEnd < 0) return null;
        var zipPath = normalized[..(zipEnd + 4)];
        var entryName = normalized[(zipEnd + 5)..];
        if (!File.Exists(zipPath)) return null;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.GetEntry(entryName)
                        ?? archive.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), entryName, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            var target = Path.Combine(Path.GetTempPath(), "c4gen", "zip", Path.GetFileNameWithoutExtension(zipPath), entryName.Replace('/', Path.DirectorySeparatorChar));
            var stale = !File.Exists(target) || File.GetLastWriteTimeUtc(target) < File.GetLastWriteTimeUtc(zipPath);
            if (stale)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
                entry.ExtractToFile(target, overwrite: true);
                File.SetAttributes(target, FileAttributes.ReadOnly);
            }
            return target;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
