using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tools.C4Gen.Analysis;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Engine;

/// <summary>
/// Кэш собранных фактов по проекту: &lt;out&gt;/.c4gen/cache.json.
/// Ключ — отпечаток входных файлов проекта (путь, размер, время изменения) + отпечаток настроек сбора
/// (config.ScanFingerprint). Сменился любой файл или настройка — проект разбирается заново.
/// Кэшируется состояние ДО IntegrationEventResolver (он межпроектный и дешёвый).
/// </summary>
internal sealed class FactsCache
{
    private const int Version = 8; // 8: файлы шлюзов и все строки совпадений кода. 7: факты ConfigKey (подсказки путей карточки «Найти по»); 6: факты CodeMatch и ConfigMatch способов поиска реестра; 2: находки правил кода (CodeIssues); 3: YARP по форме секции; 4: адреса gRPC в конфиге, Send не шины; 5: ключи GrpcUrl/GrpcAddress

    private sealed record TypeSite(string Type, string File, int Line);

    private sealed class Entry
    {
        public string Hash { get; set; } = "";
        public List<SourceFact> Facts { get; set; } = [];
        public List<GatewayFile> GatewayFiles { get; set; } = [];
        public List<GatewayRoute> Routes { get; set; } = [];
        public Dictionary<string, List<string>> Clusters { get; set; } = [];
        public List<OpenApiDoc> OpenApi { get; set; } = [];
        public List<string> ApiReferences { get; set; } = [];
        public Dictionary<string, List<string>> TypeBases { get; set; } = [];
        public List<TypeSite> Created { get; set; } = [];
        public List<TypeSite> Handled { get; set; } = [];
        public List<CodeIssue> Issues { get; set; } = [];
    }

    private sealed class Store
    {
        public int Version { get; set; }
        public string Fingerprint { get; set; } = "";
        public Dictionary<string, Entry> Projects { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly string path;
    private readonly string fingerprint;
    private readonly Store store;
    private readonly Store next = new();

    public int Hits { get; private set; }
    public int Misses { get; private set; }

    public FactsCache(string outDir, string fingerprint, bool enabled)
    {
        path = Path.Combine(outDir, ".c4gen", "cache.json");
        this.fingerprint = fingerprint;
        next.Version = Version;
        next.Fingerprint = fingerprint;
        store = enabled ? Read() : new Store();
    }

    private Store Read()
    {
        try
        {
            if (!File.Exists(path)) return new Store();
            var loaded = JsonSerializer.Deserialize<Store>(File.ReadAllText(path), C4GenConfig.JsonOptions);
            return loaded is not null && loaded.Version == Version && loaded.Fingerprint == fingerprint ? loaded : new Store();
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            return new Store();
        }
    }

    /// <summary>Восстанавливает факты проекта из кэша, если входные файлы не менялись.</summary>
    public bool TryRestore(ProjectInfo project, string hash)
    {
        if (!store.Projects.TryGetValue(project.FullPath, out var entry) || entry.Hash != hash)
        {
            Misses++;
            return false;
        }

        project.Facts.Clear();
        project.Facts.AddRange(entry.Facts);
        project.GatewayFiles.Clear();
        project.GatewayFiles.AddRange(entry.GatewayFiles);
        project.GatewayRoutes.Clear();
        project.GatewayRoutes.AddRange(entry.Routes);
        project.GatewayClusters.Clear();
        foreach (var (cluster, addresses) in entry.Clusters)
        foreach (var address in addresses)
            project.AddClusterAddress(cluster, address);
        project.OpenApiDocs.Clear();
        project.OpenApiDocs.AddRange(entry.OpenApi);
        project.ApiReferences.Clear();
        project.ApiReferences.AddRange(entry.ApiReferences);
        project.TypeBases.Clear();
        foreach (var (type, bases) in entry.TypeBases) project.TypeBases[type] = bases.ToHashSet(StringComparer.Ordinal);
        project.CreatedTypes.Clear();
        foreach (var site in entry.Created) project.CreatedTypes.Add((site.Type, site.File, site.Line));
        project.HandledTypes.Clear();
        foreach (var site in entry.Handled) project.HandledTypes.Add((site.Type, site.File, site.Line));
        project.CodeIssues.Clear();
        project.CodeIssues.AddRange(entry.Issues);

        next.Projects[project.FullPath] = entry;
        Hits++;
        return true;
    }

    public void Remember(ProjectInfo project, string hash) =>
        next.Projects[project.FullPath] = new Entry
        {
            Hash = hash,
            Facts = project.Facts.ToList(),
            GatewayFiles = project.GatewayFiles.ToList(),
            Routes = project.GatewayRoutes.ToList(),
            Clusters = project.GatewayClusters.ToDictionary(c => c.Key, c => c.Value.Order(StringComparer.Ordinal).ToList()),
            OpenApi = project.OpenApiDocs.ToList(),
            ApiReferences = project.ApiReferences.ToList(),
            TypeBases = project.TypeBases.ToDictionary(t => t.Key, t => t.Value.Order(StringComparer.Ordinal).ToList()),
            Created = project.CreatedTypes.Select(t => new TypeSite(t.Type, t.File, t.Line)).ToList(),
            Handled = project.HandledTypes.Select(t => new TypeSite(t.Type, t.File, t.Line)).ToList(),
            Issues = project.CodeIssues.ToList(),
        };

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(next, C4GenConfig.JsonOptions), new UTF8Encoding(false));
        }
        catch (IOException)
        {
            // кэш — не обязателен
        }
    }

    /// <summary>Отпечаток входных файлов проекта: .csproj, *.cs, конфиги, спеки, конфиги генераторов клиентов, каталог endpoints.</summary>
    public static string HashInputs(ProjectInfo project, C4GenConfig config)
    {
        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { project.FullPath };
        files.UnionWith(project.SourceFiles);
        if (Directory.Exists(project.ProjectDir))
        {
            files.UnionWith(AppSettingsScanner.ConfigFiles(project, config.Scan.ConfigFiles));
            foreach (var pattern in config.Scan.OpenApi.Concat(config.Advanced.ApiClientConfigs))
                files.UnionWith(Paths.ExpandGlob(project.ProjectDir, pattern));
            if (project.IsFrontend)
                foreach (var pattern in config.Scan.Frontend.EndpointFiles)
                    files.UnionWith(Paths.ExpandGlob(project.ProjectDir, pattern));
        }

        var sb = new StringBuilder();
        foreach (var file in files)
        {
            var info = new FileInfo(file);
            sb.Append(file).Append('|');
            if (info.Exists) sb.Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks);
            sb.Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
