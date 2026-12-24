namespace Tools.C4Gen.Cli;

internal enum Command { Generate, Check, Init, Scaffold, Diff, Analyze, Schema, Explain, Worker, ValidateFragment, Link, Analyzers, Trust, Untrust, CodeAnalysis, Diagnose, Decode, Rules, Template, Elements, CheckConfig, Help }

internal sealed record CliOptions(
    Command Command,
    IReadOnlyList<string> Inputs,
    string? OutputDir,
    string? ConfigPath,
    string? Argument,
    bool Snapshot,
    bool NoCache,
    bool Verbose,
    bool Write = false,
    string? From = null,
    string? To = null,
    bool NoPackages = false,
    bool Accept = false,
    string FailOn = "new",
    string MinSeverity = "warning",
    Engine.AnalyzerMode Analyzers = Engine.AnalyzerMode.InProcess,
    bool Code = false,
    string? Only = null,
    string? Name = null,
    string? Where = null,
    int Limit = 50,
    bool Watch = false,
    bool NewOnly = false,
    bool Apply = false,
    bool All = false,
    string? EnvironmentOverride = null,
    bool ListRules = false,
    bool DryRun = false,
    IReadOnlyDictionary<string, string>? TemplateValues = null)
{
    private static readonly Dictionary<string, Command> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["generate"] = Command.Generate, ["gen"] = Command.Generate,
        ["check"] = Command.Check,
        ["init"] = Command.Init,
        ["scaffold"] = Command.Scaffold,
        ["diff"] = Command.Diff,
        ["analyze"] = Command.Analyze, ["quality"] = Command.Analyze,
        ["sonar"] = Command.CodeAnalysis, ["code-analysis"] = Command.CodeAnalysis,
        ["diagnose"] = Command.Diagnose, ["diagnostics"] = Command.Diagnose,
        ["decode"] = Command.Decode,
        ["rules"] = Command.Rules,
        ["template"] = Command.Template,
        ["elements"] = Command.Elements,
        ["check-config"] = Command.CheckConfig,
        ["validate-fragment"] = Command.ValidateFragment,
        ["link"] = Command.Link,
        ["analyzers"] = Command.Analyzers,
        ["trust"] = Command.Trust,
        ["untrust"] = Command.Untrust,
        ["schema"] = Command.Schema,
        ["explain"] = Command.Explain,
        ["worker"] = Command.Worker,
        ["help"] = Command.Help,
    };

    public static CliOptions? Parse(string[] args)
    {
        var command = Command.Generate;
        string? environment = null;
        string? output = null, config = null, argument = null;
        var inputs = new List<string>();
        bool snapshot = false, noCache = false, verbose = false, write = false;
        string? from = null, to = null;
        bool noPackages = false, accept = false, code = false, listRules = false;
        string failOn = "new", minSeverity = "warning";
        string? only = null, name = null, where = null;
        var limit = 50;
        var watch = false;
        bool newOnly = false, apply = false, all = false;
        var analyzers = Engine.AnalyzerMode.InProcess;

        var values = new Dictionary<string, string>();
        bool dryRun = false;
        var start = 0;
        if (args.Length > 0 && Commands.TryGetValue(args[0], out var parsed))
        {
            command = parsed;
            start = 1;
        }

        for (var i = start; i < args.Length; i++)
        {
            var arg = args[i];
            if (command == Command.Template && argument == "new" && arg.StartsWith('-') &&
                arg is not ("--help" or "-h" or "-c" or "--config"))
            {
                if (arg == "--dry-run") dryRun = true;
                else if (!arg.StartsWith("--") || arg is "--force" or "--" || i + 1 == args.Length || args[i + 1].StartsWith("--") ||
                    !values.TryAdd(arg[2..], args[++i]))
                {
                    Console.Error.WriteLine($"Недопустимый параметр, повтор или нет значения: {arg}");
                    return null;
                }
                continue;
            }
            switch (arg)
            {
                case "-h" or "--help" or "/?":
                    return null;
                case "-o" or "--out" when i + 1 < args.Length:
                    output = args[++i];
                    break;
                case "-c" or "--config" when i + 1 < args.Length:
                    config = args[++i];
                    break;
                case "--environment":
                    if (i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                    {
                        Console.Error.WriteLine("Укажите имя окружения после --environment.");
                        return null;
                    }
                    environment = args[++i].Trim();
                    break;
                case "--json" or "--snapshot":
                    snapshot = true;
                    break;
                case "--from" when i + 1 < args.Length:
                    from = args[++i];
                    break;
                case "--to" when i + 1 < args.Length:
                    to = args[++i];
                    break;
                case "--write":
                    write = true;
                    break;
                case "--no-packages":
                    noPackages = true;
                    break;
                case "--rules" when command == Command.Analyze:
                    listRules = true;
                    break;
                case "--accept":
                    accept = true;
                    break;
                case "--code":
                    code = true;
                    break;
                case "--fail-on" when i + 1 < args.Length:
                    failOn = args[++i].ToLowerInvariant();
                    if (failOn is not ("new" or "any" or "none"))
                    {
                        Console.Error.WriteLine("--fail-on: new | any | none");
                        return null;
                    }
                    break;
                case "--min-severity" when i + 1 < args.Length:
                    minSeverity = args[++i].ToLowerInvariant();
                    if (minSeverity is not ("info" or "warning" or "error"))
                    {
                        Console.Error.WriteLine("--min-severity: info | warning | error");
                        return null;
                    }
                    break;
                case "--no-cache":
                    noCache = true;
                    break;
                case "--analyzers" or "--analyzers=process":
                    analyzers = Engine.AnalyzerMode.Process;
                    break;
                case "--analyzers=inproc":
                    analyzers = Engine.AnalyzerMode.InProcess;
                    break;
                case "--analyzers=legacy": // прямой движок v2 без фрагмента — для сравнения и диагностики
                    analyzers = Engine.AnalyzerMode.Legacy;
                    break;
                case "--check": // совместимость с v1
                    command = Command.Check;
                    break;
                case "--init":
                    command = Command.Init;
                    break;
                case "-v" or "--verbose":
                    verbose = true;
                    break;
                case "--only" when i + 1 < args.Length:
                    only = args[++i];
                    break;
                case "--where" when i + 1 < args.Length:
                    where = args[++i];
                    break;
                case "--limit" when i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedLimit):
                    limit = parsedLimit;
                    i++;
                    break;
                case "--watch":
                    watch = true;
                    break;
                case "--new":
                    newOnly = true;
                    break;
                case "--apply":
                    apply = true;
                    break;
                case "--all":
                    all = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"Неизвестный параметр: {arg}");
                        return null;
                    }
                    // explain <ref> [путь], trust/untrust <id|манифест>
                    // rules <test> — подкоманда
                    if (command is Command.Explain or Command.Trust or Command.Untrust or Command.Decode or Command.Rules or Command.Template && argument is null) argument = arg;
                    // rules new <имя>, rules facts <вид>: второе слово — имя, если это не существующая папка
                    else if (command == Command.Rules && name is null && argument is "new" or "facts" or "api" && !Directory.Exists(arg)) name = arg;
                    else if (command == Command.Template && argument == "new" && name is null) name = arg;
                    else if (command == Command.Template && argument == "check" && name is null &&
                             inputs.Count == 0 && !Directory.Exists(arg)) name = arg;
                    else inputs.Add(arg);
                    break;
            }
        }

        if (command == Command.Help) return null;
        if (command is Command.Explain or Command.Decode or Command.Rules && argument is null)
        {
            Console.Error.WriteLine(command switch
            {
                Command.Rules => "rules: укажите подкоманду: test, facts, new, init, api (c4gen help).",
                Command.Explain => "explain: укажите элемент (fqn, id, заголовок или имя проекта).",
                _ => "decode: укажите текст с псевдонимами в кавычках: c4gen decode \"W07Gateway → w12_db\" [папка].",
            });
            return null;
        }
        if (inputs.Count == 0) inputs.Add(Directory.GetCurrentDirectory());
        // worker получает выбор профиля только в запросе Desktop.
        if (command != Command.Worker && environment is null)
        {
            var variable = Environment.GetEnvironmentVariable("C4GEN_ENVIRONMENT");
            if (!string.IsNullOrWhiteSpace(variable)) environment = variable.Trim();
        }
        return new CliOptions(command, inputs.Select(p => Path.GetFullPath(p)).ToList(), output, config, argument, snapshot, noCache, verbose, write, from, to,
            noPackages, accept, failOn, minSeverity, analyzers, code, only, name, where, limit, watch, newOnly, apply, all, environment, listRules, dryRun, values);
    }

    public static void PrintUsage() => Console.WriteLine("""
        c4gen — LikeC4-модель (C4: контекст, контейнеры, компоненты) из папки: .NET (.slnx/.sln), фронты, конфиги, спеки,
        сборки модов Factorio и другие экосистемы — каждую разбирает свой анализатор, найденный в папке сам.

        Использование:
          c4gen [generate] [папка] [-c c4gen.json] [-o docs/c4] [--no-cache] [--json] [-v]
                                             x.slnx вместо папки — сузить .NET до этих солюшенов (папка — их папка)
          c4gen check      [папка]           проверить, что модель актуальна (код 3 — устарела; для CI)
          c4gen init       [папка]           создать c4gen.json из найденного (как scaffold --write) и c4gen.schema.json
          c4gen scaffold   [папка] [--write] обратная генерация: найденное и угаданное → явный конфиг.
                                             Без --write — c4gen.proposed.json; с --write — дописать в c4gen.json (копия .bak)
          c4gen elements   [папка] [--new] [--apply [--all]]
                                             реестр «Элементы» против модели: какие записи найдены, какие нет,
                                             какие элементы модели не описаны («найдено N новых»). --new — только новые;
                                             --apply — добавить новые в c4gen.json (копия .bak), библиотеки — только с --all
          c4gen check-config [папка | c4gen.json] [-c c4gen.json]
                                             формат конфига: все места не в формате c4gen сразу (а не первое, как при
                                             загрузке) — путь, строка, что не так, подсказка, «было → станет»;
                                             затем отдельным списком ссылки: system, kind, to, owner, повторы id,
                                             пустые обязательные поля (ошибки) и выключенные цели, имя проекта
                                             вместо id, скрытые поля (предупреждения). Код 1 — не в формате или есть
                                             ошибки ссылок. Заменить с подтверждением — Desktop, «Настройки»
          c4gen diff       [папка] [--from base|prev|<id>] [--to <id>] [-o изменения.md]
                                             изменения модели между запусками (Markdown для ADR / PR)
          c4gen validate-fragment <фрагмент.json…> [манифест c4gen-analyzer.json…]
                                             проверка фрагмента анализатора (протокол v1)
          c4gen link       <фрагмент.json…> [манифест…] [-o связи.md]
                                             сопоставить контракты фрагментов: какие связи построит оркестратор
          c4gen template new <имя> [папка] [--параметр значение ...] [--dry-run]
          c4gen template check [имя] [папка] [-o отчёт.md|отчёт.sarif]
                           [--fail-on new|any|none] [--min-severity info|warning|error]
                                             только шаблоны, без записи базы. Для Lua check собираются факты
          c4gen analyze    [папка] --rules   встроенные правила, шаблоны и проверки Lua без запуска анализа
          c4gen analyze    [папка] [-o отчёт.md|отчёт.sarif] [--no-packages] [--accept]
                           [--fail-on new|any|none] [--min-severity info|warning|error]
                                             качество архитектуры: циклы, слои, чужие внутренности, общий DbContext,
                                             Outbox, фронты в обход шлюза, уязвимые пакеты (NuGet, npm).
                                             --accept — принять текущие находки как базовую линию;
                                             код 4 — есть новые находки уровня ≥ min-severity (для CI)
          c4gen sonar      [папка] [-o отчёт.md|отчёт.sarif] [--accept] [--fail-on …] [--min-severity …]
                                             проверка кода сторонними анализаторами (по умолчанию SonarAnalyzer.CSharp):
                                             dotnet build солюшенов с анализаторами без правки репозитория, отчёты —
                                             в <out>/.c4gen/roslyn; дальше их находки видны при каждой генерации.
                                             Пакеты и правила — analyzers.dotnet.settings (codeAnalyzers…). То же: analyze --code
          c4gen diagnose   [папка]           диагностический отчёт для доработки c4gen: где модель, возможно, построена
                                             неверно (ресурс из чужой библиотеки, шлюз с БД, догадки, вызовы без адресата,
                                             циклы, мёртвые правила конфига). Обезличенно: имена → W07/w12, общие слова и
                                             публичные пакеты — как есть. <out>/.c4gen/diagnostics: preview/ — посмотреть,
                                             *.zip — отправить, mapping.json — расшифровка (не отправлять)
          c4gen decode "<текст>" [папка]     расшифровать псевдонимы из отчёта (W07Gateway → PolicyGateway)
          c4gen analyzers  [папка]           какие экосистемы найдены в папке и кто участвует в сборке
          c4gen trust      [id | манифест]   доверить запуск анализатору не из поставки (без аргумента — список)
          c4gen untrust    <id>              отозвать доверие
          c4gen schema     [-o файл]         JSON Schema конфига (подсказки в VS Code/Rider)
          c4gen explain <элемент> [папка]    почему у элемента такие связи (доказательства file:line)
          c4gen rules init [папка]           папка правил: README, .luarc.json, c4gen.d.lua (подсказки в VS Code)
          c4gen rules new <имя> [--from grpc|grpc-sdk|yarp|endpoints|events|manual] [папка]
                                             новое правило из заготовки
          c4gen rules facts [вид] [--where "file_not=**/obj/**;project=*.Api"] [--limit 30] [папка]
                                             какие факты есть (без вида — сколько каких)
          c4gen rules test [папка] [--only имя] [--watch]
                                             правила проекта (.c4gen/rules/**/*.lua): что добавил каждый файл, ключи link
                                             без пары, вывод show/print, ошибки с файл:строка; код 1 — ошибка или expect;
                                             --watch — перезапуск при сохранении правил
          c4gen rules api [функция]          справка по API правил; с именем — описание и пример (rules api link)
          c4gen worker                       режим для Desktop: JSON-строки через stdin/stdout

        Параметры:
          --environment  имя окружения (приоритет: флаг, C4GEN_ENVIRONMENT, конфиг)
          -c, --config   путь к c4gen.json (по умолчанию — в папке)
          -o, --out      папка модели (по умолчанию output из конфига или <папка>/docs/c4)
          --no-cache     разобрать всё заново (кэш фактов — <out>/.c4gen/cache.json)
          --json         записать c4gen.snapshot.json — сырые факты по проектам
          -v, --verbose  подробный вывод
          --analyzers    анализатор .NET — отдельным процессом c4gen-dotnet (по умолчанию — в этом процессе,
                         тот же фрагмент по протоколу v1, как у остальных анализаторов);
                         --analyzers=legacy — прямой движок v2 без фрагмента (сравнение, диагностика)
        """);
}
