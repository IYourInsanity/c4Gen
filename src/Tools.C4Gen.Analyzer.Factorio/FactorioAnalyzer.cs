using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>
/// Анализатор сборки модов Factorio: моды — контейнеры системы «сборка», этапы загрузки (settings, data, control) — компоненты,
/// игра и DLC — внешняя система. Связи: зависимости (обязательные, необязательные, несовместимости), require между модами,
/// remote.call, правки чужих прототипов (data.raw), подписки на события игры. Правила: FAC001–FAC004 (порядок загрузки),
/// FAC101–FAC106 (рассинхронизация и жизненный цикл, <see cref="ModLinter"/>), FAC201–FAC213 (сверка с API игры, <see cref="ApiLinter"/>),
/// FAC301–FAC306 (стадия данных, <see cref="DataLinter"/>), FAC401–FAC406 (качество Lua и производительность, <see cref="QualityLinter"/>).
/// </summary>
/// <remarks>
/// Настройки (analyzers.factorio.settings): mods — папка модов (по умолчанию корень, если в нём mod-list.json или моды),
/// modList — путь к mod-list.json, includeDisabled — показывать выключенные моды, title — название сборки.
/// </remarks>
public sealed class FactorioAnalyzer : IAnalyzer
{
    public const string Id = "factorio";
    private const string Prefix = Id + ":";
    private static readonly string[] Stages =
        ["settings", "settings-updates", "settings-final-fixes", "data", "data-updates", "data-final-fixes", "control"];

    private AnalyzerContext? context;

    public AnalyzerRef Info { get; } = new()
    {
        Id = Id,
        Version = typeof(FactorioAnalyzer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
    };

    public Task InitializeAsync(AnalyzerContext context, CancellationToken ct)
    {
        this.context = context;
        return Task.CompletedTask;
    }

    /// <summary>Отпечаток: версия анализатора, mod-list.json, имена, размеры и даты модов, настройки — без чтения Lua.</summary>
    public Task<string?> FingerprintAsync(CancellationToken ct)
    {
        var ctx = context ?? throw new InvalidOperationException("fingerprint до initialize");
        var (modsDir, modList, mainDir) = Paths(ctx);
        var sb = new StringBuilder();
        // версия анализатора и разборщика — после обновления кэш не годится
        sb.Append(Info.Version).Append('|').Append(typeof(Loretta.CodeAnalysis.Lua.LuaSyntaxTree).Assembly.GetName().Version).Append('\n');
        if (File.Exists(modList)) sb.Append(File.ReadAllText(modList));
        var entries = new List<string>();
        if (mainDir is not null) entries.Add(mainDir);                       // основной мод — по его Lua и info.json
        if (modsDir is not null && modsDir != mainDir) entries.AddRange(Directory.EnumerateFileSystemEntries(modsDir).Order(StringComparer.Ordinal));
        foreach (var entry in entries)
        {
            // zip — по размеру и дате; папка мода (разработка) — по её Lua и info.json: дата папки правку файла не ловит
            var files = Directory.Exists(entry)
                ? Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories)
                    .Where(f => f.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) || f.EndsWith("info.json", StringComparison.OrdinalIgnoreCase)
                                || f.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
                    .Where(f => !Path.GetRelativePath(entry, f).Replace('\\', '/').Split('/')[0].StartsWith('.'))
                    .Order(StringComparer.Ordinal)
                    .ToList()
                : [entry];
            foreach (var file in files)
            {
                var info = new FileInfo(file);
                sb.Append(file).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }
        }
        sb.Append(ctx.Config.ToJsonString());
        return Task.FromResult<string?>("sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant());
    }

    public async Task<Fragment> AnalyzeAsync(AnalyzeOptions options, IProgress<AnalyzerProgress> progress, CancellationToken ct)
    {
        var ctx = context ?? throw new InvalidOperationException("analyze до initialize");
        var (modsDir, modList, mainDir) = Paths(ctx);
        var settings = ctx.Config;
        // официальное API игры: папка doc-html (api), кэш или lua-api.factorio.com
        var apiNotes = new List<string>();
        string Resolve(string path) => Path.GetFullPath(Path.Combine(ctx.Root, Environment.ExpandEnvironmentVariables(path)));
        var api = settings["checkApi"]?.GetValue<bool>() == false
            ? null
            : await Task.Run(() => FactorioApiSource.Load(
                settings["api"]?.GetValue<string>() is { Length: > 0 } folder ? Resolve(folder) : null,
                settings["apiVersion"]?.GetValue<string>() is { Length: > 0 } v ? v : "latest",
                settings["apiDownload"]?.GetValue<bool>() != false,
                apiNotes, ct), ct);
        var fragment = await Task.Run(() => Analyze(modsDir, modList,
            settings["includeDisabled"]?.GetValue<bool>() == true,
            settings["title"]?.GetValue<string>(),
            Info.Version, progress, ct, api, mainDir, EnvironmentOf(settings)), ct);
        foreach (var note in apiNotes)
            fragment.Diagnostics.Add(new FragmentDiagnostic { Level = "info", Category = "API Factorio", Message = note });
        fragment.Fingerprint = await FingerprintAsync(ct);
        return fragment;
    }

    /// <summary>Папка модов игры по умолчанию (Windows: %AppData%\Factorio\mods).</summary>
    public static string DefaultModsDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Factorio", "mods");

    /// <summary>
    /// Папка профиля с info.json — это основной мод (репозиторий), окружение берётся из папки модов (настройка mods,
    /// по умолчанию — папка модов игры). Без info.json — папка профиля или mods и есть сборка.
    /// </summary>
    private static (string? ModsDir, string ModList, string? MainDir) Paths(AnalyzerContext ctx)
    {
        string Resolve(string path) => Path.GetFullPath(Path.Combine(ctx.Root, Environment.ExpandEnvironmentVariables(path)));
        var configured = ctx.Config["mods"]?.GetValue<string>() is { Length: > 0 } mods ? Resolve(mods) : null;
        var mainDir = File.Exists(Path.Combine(ctx.Root, "info.json")) ? ctx.Root : null;
        string? modsDir;
        if (mainDir is not null) modsDir = configured ?? DefaultModsDir();
        else modsDir = configured ?? ctx.Root;
        if (!Directory.Exists(modsDir))
        {
            if (mainDir is null) throw new DirectoryNotFoundException($"Папка модов не найдена: {modsDir}");
            modsDir = null; // основной мод есть — анализируем его без окружения (предупреждение — в анализе)
        }
        var modList = ctx.Config["modList"]?.GetValue<string>() is { Length: > 0 } list ? Resolve(list)
            : Path.Combine(modsDir ?? ctx.Root, "mod-list.json");
        return (modsDir, modList, mainDir);
    }

    private static EnvironmentOptions EnvironmentOf(JsonObject settings) => new(
        Int(settings["requiredDepth"]) ?? 0,
        Int(settings["optionalDepth"]) ?? 1,
        settings["dependents"]?.GetValue<bool>() != false,
        settings["lintEnvironment"]?.GetValue<bool>() == true);

    /// <summary>Число из настроек: форма Desktop пишет числа как double.</summary>
    private static int? Int(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<int>(out var i) ? i : value.TryGetValue<double>(out var d) ? (int)d : null
        : null;

    // ================================================================== анализ

    /// <param name="api">Официальное API для сверки (FAC2xx); null — сверка пропускается.</param>
    /// <param name="mainDir">Папка основного мода (репозиторий): анализируется он и его окружение из <paramref name="modsDir"/>.</param>
    public static Fragment Analyze(string? modsDir, string? modListPath, bool includeDisabled, string? title, string version,
        IProgress<AnalyzerProgress>? progress, CancellationToken ct, FactorioApi? api = null,
        string? mainDir = null, EnvironmentOptions? environment = null)
    {
        var warnings = new List<string>();
        progress?.Report(new AnalyzerProgress("discover", mainDir ?? modsDir ?? ""));
        List<Mod> mods;
        Mod? main = null;
        if (mainDir is not null)
        {
            main = ModReader.ReadFolder(mainDir, "", warnings) ?? throw new InvalidDataException($"{mainDir}/info.json не читается");
            if (modsDir is null)
            {
                warnings.Add($"Папка модов не найдена ({DefaultModsDir()}): {main.Name} анализируется без зависимостей. Укажите её в настройке mods.");
                main.Role = "main";
                mods = [main];
            }
            else
            {
                // только info.json всех модов → граф → Lua только у окружения; пути — абсолютные (моды вне профиля)
                var available = ModReader.ReadHeaders(modsDir, warnings, absolute: true);
                var modList = ModReader.ReadModList(modListPath ?? Path.Combine(modsDir, "mod-list.json"), warnings);
                mods = ModEnvironment.Build(main, available, modList, environment ?? new EnvironmentOptions(), warnings);
                foreach (var mod in mods) ModReader.LoadFiles(mod);
            }
        }
        else mods = ModReader.ReadAll(modsDir!, modListPath, includeDisabled, warnings);
        var byName = mods.ToDictionary(m => m.Name, StringComparer.Ordinal);

        var fragment = new Fragment
        {
            Analyzer = new AnalyzerRef { Id = Id, Version = version },
            Root = (mainDir ?? modsDir!).Replace('\\', '/'),
        };
        var modpackId = Prefix + "modpack";
        fragment.Elements.Add(new FragmentElement
        {
            Id = modpackId,
            C4 = C4Levels.System,
            Kind = "modpack",
            Title = title ?? (main is not null
                ? $"Окружение мода {main.Title}"
                : $"Сборка модов ({Path.GetFileName(Path.TrimEndingDirectorySeparator(modsDir!))})"),
            Metadata =
            {
                ["enabledMods"] = mods.Count(m => m.Enabled).ToString(),
                ["source"] = main is not null ? "основной мод и папка модов" : File.Exists(modListPath ?? "") ? "mod-list.json" : "папка модов",
            },
        });

        // ---- сканирование Lua
        var facts = new Dictionary<Mod, Dictionary<string, LuaFacts>>();
        for (var i = 0; i < mods.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var mod = mods[i];
            progress?.Report(new AnalyzerProgress("analyze", mod.Name, i + 1, mods.Count));
            facts[mod] = mod.LuaFiles.ToDictionary(f => f.Key, f => LuaScanner.Scan(f.Value), StringComparer.Ordinal);
        }

        // ---- кто что объявил: прототипы и remote-интерфейсы (первый в порядке имён — владелец)
        var prototypeOwner = new Dictionary<string, Mod>(StringComparer.Ordinal);
        var interfaceOwner = new Dictionary<string, Mod>(StringComparer.Ordinal);
        foreach (var mod in mods)
        foreach (var (file, f) in facts[mod])
        {
            foreach (var (prototype, _) in f.Defines) prototypeOwner.TryAdd(prototype, mod);
            foreach (var (iface, functions, line) in f.Interfaces)
            {
                interfaceOwner.TryAdd(iface, mod);
                foreach (var fn in functions.DefaultIfEmpty("*"))
                    fragment.Provides.Add(new ContractProvide
                    {
                        Element = Prefix + mod.Name,
                        Contract = new Contract("factorio.remote", $"{iface}.{fn}"),
                        Evidence = [new EvidenceRef(mod.Evidence(file), line, $"remote.add_interface(\"{iface}\")")],
                    });
            }
        }

        var relations = new RelationSet();
        var gameElements = new SortedSet<string>(StringComparer.Ordinal);
        string Target(string modName)
        {
            if (byName.ContainsKey(modName)) return Prefix + modName;
            gameElements.Add(ModReader.BuiltIn.ContainsKey(modName) ? modName : "base");
            return Prefix + (ModReader.BuiltIn.ContainsKey(modName) ? modName : "base");
        }

        foreach (var mod in mods)
        {
            var modId = Prefix + mod.Name;
            var info = mod.Evidence("info.json");

            // ---- единица и элементы
            var unit = new FragmentUnit
            {
                Id = modId,
                Name = mod.Name,
                Kind = "mod",
                Version = mod.Version,
                Path = info,
                Group = "mod-list.json",
            };
            foreach (var dep in mod.Dependencies)
                unit.DependsOn.Add(new UnitDependency
                {
                    Unit = byName.ContainsKey(dep.Name) ? Prefix + dep.Name : dep.Name,
                    Kind = dep.Kind switch
                    {
                        ModDependencyKind.Optional or ModDependencyKind.HiddenOptional => DependencyKinds.Optional,
                        ModDependencyKind.Incompatible => DependencyKinds.Incompatible,
                        _ => DependencyKinds.Required,
                    },
                    Version = dep.Constraint,
                    Evidence = new EvidenceRef(info, dep.Line, dep.Raw),
                });
            fragment.Units.Add(unit);

            fragment.Elements.Add(new FragmentElement
            {
                Id = modId,
                C4 = C4Levels.Container,
                Kind = "mod",
                Title = mod.Title,
                Technology = "Lua",
                Description = mod.Title == mod.Name ? null : mod.Name,
                Parent = modpackId,
                Units = [modId],
                Tags = TagsOf(mod),
                Metadata = { ["version"] = mod.Version },
            });
            foreach (var stage in Stages.Where(s => mod.LuaFiles.ContainsKey(s + ".lua")))
                fragment.Elements.Add(new FragmentElement
                {
                    Id = $"{modId}.{stage}",
                    C4 = C4Levels.Component,
                    Kind = "stage",
                    Title = stage,
                    Technology = "Lua",
                    Parent = modId,
                });

            // ---- зависимости
            foreach (var dep in mod.Dependencies)
            {
                if (dep.Name == mod.Name) continue;
                var known = byName.ContainsKey(dep.Name) || ModReader.BuiltIn.ContainsKey(dep.Name);
                var evidence = new EvidenceRef(info, dep.Line, dep.Raw);
                switch (dep.Kind)
                {
                    case ModDependencyKind.Incompatible:
                        if (byName.TryGetValue(dep.Name, out var other) && other.Enabled && mod.Enabled)
                        {
                            relations.Add(modId, Prefix + dep.Name, "incompatible", dep.Constraint, evidence);
                            fragment.Findings.Add(Finding("FAC004", "Error", mod, $"{mod.Name} несовместим с {dep.Name}, но оба включены — игра не загрузится.",
                                info, dep.Line, $"{mod.Name}|{dep.Name}"));
                        }
                        break;
                    case ModDependencyKind.Optional or ModDependencyKind.HiddenOptional:
                        if (known) relations.Add(modId, Target(dep.Name), "optional", dep.Constraint, evidence);
                        break;
                    default:
                        if (known) relations.Add(modId, Target(dep.Name), "depends", dep.Constraint, evidence);
                        else if (main is null) fragment.Diagnostics.Add(new FragmentDiagnostic
                        {
                            Level = "warning",
                            Category = "зависимости",
                            Message = $"{mod.Name}: обязательная зависимость {dep.Name} не найдена в папке модов (или выключена)",
                            File = info,
                            Line = dep.Line,
                        });
                        break;
                }
            }

            // ---- Lua: require между модами, правки прототипов, remote.call, события
            var guards = facts[mod].Values.SelectMany(f => f.ModGuards).ToHashSet(StringComparer.Ordinal);
            var interfaceGuards = facts[mod].Values.SelectMany(f => f.InterfaceGuards).ToHashSet(StringComparer.Ordinal);
            var declared = mod.Dependencies.Where(d => d.Declared).ToDictionary(d => d.Name, StringComparer.Ordinal);
            var unguarded = new HashSet<string>(StringComparer.Ordinal);

            void CheckOptional(Mod owner, string file, int line, string what)
            {
                // необязательная зависимость, а обращение без проверки, включён ли мод
                if (declared.TryGetValue(owner.Name, out var dep)
                    && dep.Kind is ModDependencyKind.Optional or ModDependencyKind.HiddenOptional
                    && !guards.Contains(owner.Name)
                    && unguarded.Add(owner.Name + "|" + what))
                    fragment.Findings.Add(Finding("FAC003", "Warning", mod,
                        $"{mod.Name} обращается к {owner.Name} ({what}) без проверки active_mods/mods, а зависимость необязательная.",
                        mod.Evidence(file), line, $"{mod.Name}|{owner.Name}|{what}"));
            }

            foreach (var (file, f) in facts[mod])
            {
                var source = StageOf(file) is { } stage ? $"{modId}.{stage}" : modId;

                foreach (var (module, line) in f.Requires)
                {
                    if (!module.StartsWith("__", StringComparison.Ordinal)) continue;
                    var end = module.IndexOf("__", 2, StringComparison.Ordinal);
                    if (end < 0) continue;
                    var other = module[2..end];
                    if (other == mod.Name) continue;
                    relations.Add(modId, Target(other), "require", module[(end + 2)..].TrimStart('/'), new EvidenceRef(mod.Evidence(file), line, $"require(\"{module}\")"));
                }

                foreach (var (prototype, line, text) in f.RawAccess)
                {
                    if (prototypeOwner.TryGetValue(prototype, out var owner))
                    {
                        if (owner == mod) continue;
                        relations.Add(modId, Prefix + owner.Name, "patches", prototype, new EvidenceRef(mod.Evidence(file), line, text));
                        if (!declared.ContainsKey(owner.Name))
                            fragment.Findings.Add(Finding("FAC001", "Warning", mod,
                                $"{mod.Name} правит {prototype} мода {owner.Name}, но {owner.Name} нет в его dependencies: порядок загрузки не гарантирован.",
                                mod.Evidence(file), line, $"{mod.Name}|{prototype}"));
                        else CheckOptional(owner, file, line, prototype);
                    }
                    else
                    {
                        // прототип не объявлен ни одним модом сборки — значит, игры
                        relations.Add(modId, Target("base"), "patches", prototype, new EvidenceRef(mod.Evidence(file), line, text));
                    }
                }

                foreach (var (iface, function, line) in f.RemoteCalls)
                {
                    var evidence = new EvidenceRef(mod.Evidence(file), line, $"remote.call(\"{iface}\", \"{function}\", …)");
                    if (!interfaceOwner.TryGetValue(iface, out var owner))
                    {
                        fragment.Diagnostics.Add(new FragmentDiagnostic
                        {
                            Level = "info",
                            Category = "remote",
                            Message = $"{mod.Name}: remote-интерфейс «{iface}» не объявлен ни одним модом сборки",
                            File = evidence.File,
                            Line = line,
                        });
                        continue;
                    }
                    if (owner == mod) continue;
                    relations.Add(source, Prefix + owner.Name, "remote", $"{iface}.{function}", evidence);
                    // remote.interfaces["…"] — вызов под проверкой, порядок загрузки ему не важен
                    if (!declared.ContainsKey(owner.Name) && !interfaceGuards.Contains(iface))
                        fragment.Findings.Add(Finding("FAC002", "Warning", mod,
                            $"{mod.Name} вызывает remote «{iface}.{function}» мода {owner.Name}, но {owner.Name} нет в его dependencies.",
                            evidence.File, line, $"{mod.Name}|{iface}.{function}"));
                    else if (declared.ContainsKey(owner.Name) && !interfaceGuards.Contains(iface)) CheckOptional(owner, file, line, $"{iface}.{function}");
                }

                foreach (var (name, line) in f.Events)
                    relations.Add(Target("base"), source, "event", name, new EvidenceRef(mod.Evidence(file), line, $"script.on_event({name})"));
            }
        }

        // ---- «дополняет»: рецепты и технологии на чужих предметах, жидкостях, технологиях и рецептах
        var ownerByName = new Dictionary<string, Mod>(StringComparer.Ordinal);
        foreach (var (prototype, owner) in prototypeOwner)
        {
            var slash = prototype.IndexOf('/');
            if (slash <= 0) continue;
            var (type, name) = (prototype[..slash], prototype[(slash + 1)..]);
            var key = ContentLinks.ItemTypes.Contains(type) ? "item/" + name : type is "fluid" or "technology" or "recipe" ? $"{type}/{name}" : null;
            if (key is not null) ownerByName.TryAdd(key, owner);
        }
        foreach (var mod in mods)
        foreach (var link in ContentLinks.Scan(mod))
            if (ownerByName.TryGetValue(link.Target, out var owner) && owner != mod)
                relations.Add(Prefix + mod.Name, Prefix + owner.Name, "complements", link.Target[(link.Target.IndexOf('/') + 1)..],
                    new EvidenceRef(link.File, link.Line, link.What));

        // ---- игра и DLC: внешняя система
        foreach (var game in gameElements)
            fragment.Elements.Insert(1, new FragmentElement
            {
                Id = Prefix + game,
                C4 = C4Levels.External,
                Kind = "game",
                Title = ModReader.BuiltIn.GetValueOrDefault(game, game),
                Technology = "Factorio",
            });

        // ---- код модов: правила по документации Factorio (рассинхронизация, жизненный цикл, API, стадия данных, качество)
        var dataStage = DataLinter.CheckAll(mods);
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            var lint = ModLinter.Check(mod);
            lint.AddRange(dataStage[mod]);
            lint.AddRange(QualityLinter.Check(mod));
            if (api is not null)
            {
                lint.AddRange(ApiLinter.Check(mod, api));
                if (mod.FactorioVersion is { } wanted && !SameMinor(wanted, api.Version))
                    fragment.Diagnostics.Add(new FragmentDiagnostic
                    {
                        Level = "info",
                        Category = "API Factorio",
                        Message = $"{mod.Name}: мод под Factorio {wanted}, сверка — с API {api.Version}. Точная версия — настройка apiVersion.",
                        File = mod.Evidence("info.json"),
                    });
            }
            foreach (var f in lint)
                fragment.Findings.Add(Finding(f.Rule, f.Severity, mod, f.Message, f.File, f.Line, f.Key, f.HelpUrl));
        }
        if (api is not null) fragment.Elements.First(e => e.Id == modpackId).Metadata["factorioApi"] = api.Version;

        fragment.Relations.AddRange(relations.Build());
        // окружение: находки по коду — только основного мода (чужие моды не исправить), если не просили иначе
        if (main is not null && environment?.LintEnvironment != true)
            fragment.Findings.RemoveAll(f => f.Subject != main.Name);
        // одна находка на ключ (правка под if и сама правка — одна проблема)
        var unique = fragment.Findings.GroupBy(f => (f.RuleId, f.Key)).Select(g => g.First()).ToList();
        fragment.Findings.Clear();
        fragment.Findings.AddRange(unique);
        foreach (var warning in warnings)
            fragment.Diagnostics.Add(new FragmentDiagnostic { Level = "warning", Category = "моды", Message = warning });
        return fragment;
    }

    /// <summary>Теги мода: роль в окружении основного мода (focus — основной, по нему строится view окружения), выключен.</summary>
    private static List<string> TagsOf(Mod mod)
    {
        var tags = new List<string>();
        switch (mod.Role)
        {
            case "main": tags.AddRange(["focus", "main-mod"]); break;
            case "dependency": tags.Add("dependency"); break;
            case "dependent": tags.Add("dependent"); break;
            case "conflict": tags.Add("conflict"); break;
        }
        if (!mod.Enabled) tags.Add("disabled");
        return tags;
    }

    /// <summary>«2.0» и «2.0.72» — одна линейка; «1.1» и «2.0» — нет.</summary>
    private static bool SameMinor(string a, string b)
    {
        static string Minor(string v) => string.Join('.', v.Split('.').Take(2));
        return Minor(a) == Minor(b);
    }

    /// <summary>Файл → этап загрузки (только файлы этапов в корне мода).</summary>
    private static string? StageOf(string file) =>
        file.EndsWith(".lua", StringComparison.Ordinal) && Stages.Contains(file[..^4]) ? file[..^4] : null;

    private static FragmentFinding Finding(string rule, string severity, Mod mod, string message, string file, int line, string key, string? helpUrl = null) => new()
    {
        HelpUrl = helpUrl,
        RuleId = rule,
        Severity = severity,
        Subject = mod.Name,
        Element = Prefix + mod.Name,
        Message = message,
        File = file,
        Line = line,
        Key = key,
    };

    /// <summary>Одна связь на пару и вид: подписи — сводкой («a, b +3»), доказательства — вместе.</summary>
    private sealed class RelationSet
    {
        private readonly Dictionary<(string From, string To, string Kind), (SortedSet<string> Titles, List<EvidenceRef> Evidence)> map = new();
        private readonly List<(string From, string To, string Kind)> order = [];

        public void Add(string from, string to, string kind, string? title, EvidenceRef evidence)
        {
            if (from == to) return;
            var key = (from, to, kind);
            if (!map.TryGetValue(key, out var entry))
            {
                map[key] = entry = (new SortedSet<string>(StringComparer.Ordinal), []);
                order.Add(key);
            }
            if (!string.IsNullOrWhiteSpace(title)) entry.Titles.Add(title);
            if (entry.Evidence.Count < 20 && !entry.Evidence.Contains(evidence)) entry.Evidence.Add(evidence);
        }

        public IEnumerable<FragmentRelation> Build() => order.Select(key =>
        {
            var (titles, evidence) = map[key];
            var list = titles.ToList();
            return new FragmentRelation
            {
                From = key.From,
                To = key.To,
                Kind = key.Kind,
                Title = list.Count switch
                {
                    0 => null,
                    <= 3 => string.Join(", ", list),
                    _ => $"{list[0]}, {list[1]} +{list.Count - 2}",
                },
                Description = list.Count > 3 ? string.Join(", ", list.Take(30)) + (list.Count > 30 ? $" (+{list.Count - 30})" : "") : null,
                Evidence = evidence,
            };
        });
    }
}
