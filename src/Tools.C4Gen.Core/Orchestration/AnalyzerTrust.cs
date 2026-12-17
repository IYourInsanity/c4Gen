using System.Security.Cryptography;
using System.Text.Json;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Orchestration;

/// <summary>Анализатор, которому доверили запуск: id, где лежит манифест и отпечаток манифеста с исполняемым файлом.</summary>
public sealed class TrustedAnalyzer
{
    public string Id { get; set; } = "";
    public string Manifest { get; set; } = "";
    public string Hash { get; set; } = "";
    public DateTimeOffset TrustedAt { get; set; }
}

/// <summary>
/// Анализатор — исполняемый код. Без вопросов запускаются только анализаторы из поставки c4gen (analyzers/ рядом с ним).
/// Остальные (%AppData%\c4gen\analyzers, путь manifest из c4gen.json) — после явного доверия: c4gen trust или Desktop.
/// Доверие привязано к содержимому: изменился манифест или исполняемый файл — нужно доверить заново.
/// Готовый фрагмент (fragment в конфиге) — это данные, доверия не требует.
/// </summary>
public static class AnalyzerTrust
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>%AppData%\c4gen\trusted-analyzers.json (в тестах подменяется).</summary>
    public static string StorePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "c4gen", "trusted-analyzers.json");

    /// <summary>Анализаторы из поставки: analyzers/ рядом с c4gen.</summary>
    public static string BundledRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "analyzers");

    public static bool IsBundled(AnalyzerManifest manifest) =>
        manifest.Directory is { } dir
        && Path.GetFullPath(dir).StartsWith(Path.GetFullPath(BundledRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static bool IsTrusted(AnalyzerManifest manifest)
    {
        if (IsBundled(manifest)) return true;
        if (Hash(manifest) is not { } hash) return false;
        return Load().Any(t => string.Equals(t.Id, manifest.Id, StringComparison.OrdinalIgnoreCase) && t.Hash == hash);
    }

    /// <summary>Доверить анализатору (текущее содержимое манифеста и исполняемого файла).</summary>
    public static TrustedAnalyzer Trust(AnalyzerManifest manifest)
    {
        var hash = Hash(manifest) ?? throw new C4GenException($"Анализатор {manifest.Id}: манифест без пути — доверять нечему.");
        var entry = new TrustedAnalyzer
        {
            Id = manifest.Id,
            Manifest = Path.Combine(manifest.Directory!, AnalyzerManifest.FileName),
            Hash = hash,
            TrustedAt = DateTimeOffset.Now,
        };
        var all = Load().Where(t => !string.Equals(t.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)).Append(entry).ToList();
        Save(all);
        return entry;
    }

    public static bool Revoke(string id)
    {
        var all = Load();
        var left = all.Where(t => !string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (left.Count == all.Count) return false;
        Save(left);
        return true;
    }

    public static List<TrustedAnalyzer> Load()
    {
        try
        {
            return File.Exists(StorePath) ? JsonSerializer.Deserialize<List<TrustedAnalyzer>>(File.ReadAllText(StorePath), Json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void Save(List<TrustedAnalyzer> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        File.WriteAllText(StorePath, JsonSerializer.Serialize(all, Json));
    }

    /// <summary>sha256 манифеста и исполняемого файла (первый элемент command, если он лежит рядом с манифестом).</summary>
    public static string? Hash(AnalyzerManifest manifest)
    {
        if (manifest.Directory is not { } dir) return null;
        var manifestFile = Path.Combine(dir, AnalyzerManifest.FileName);
        if (!File.Exists(manifestFile)) return null;

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(File.ReadAllBytes(manifestFile));
        if (manifest.Command.FirstOrDefault() is { } executable && !Path.IsPathRooted(executable) && File.Exists(Path.Combine(dir, executable)))
            sha.AppendData(File.ReadAllBytes(Path.Combine(dir, executable)));
        return "sha256:" + Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public static string NotTrustedMessage(AnalyzerManifest manifest) =>
        $"Анализатор {manifest.Name} ({manifest.Id}) не запускался: он не из поставки c4gen, а ему ещё не доверяли " +
        $"(или он изменился). Проверьте {manifest.Directory} и разрешите: c4gen trust {manifest.Id} или Desktop › Анализаторы › «Доверять».";
}
