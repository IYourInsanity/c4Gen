using Tools.C4Gen.Engine;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Cli;

internal static partial class Commands
{
    private static int TemplateCheck(CliOptions options, CancellationToken ct)
    {
        if (options.Argument != "check")
            throw new C4GenException("Использование: c4gen template check [имя] [папка] или c4gen template new <имя> [папка] [--dry-run]");
        if (options.Accept)
            throw new C4GenException("Для принятия полной базовой линии используйте c4gen analyze --accept.");
        if (options.Inputs.Count != 1)
            throw new C4GenException("Укажите одно имя шаблона и одну папку профиля.");
        if (!Directory.Exists(options.Inputs[0]))
            throw new C4GenException($"Папка профиля не найдена: {options.Inputs[0]}");
        var engine = EngineOptionsOf(options with { OutputDir = null }, check: true);
        var root = C4GenEngine.RootOf(engine);
        var (config, _) = C4GenEngine.LoadConfig(options.ConfigPath, root);
        var outputDir = C4GenEngine.ResolveOutputDir(engine);
        var report = QualityAnalyzer.CheckTemplates(config, root, outputDir, options.Name, ct,
            () => C4GenEngine.Run(engine, ConsoleProgress(options.Verbose), ct));
        return WriteQualityReport(options, outputDir, report, code: false);
    }

    private static int ListQualityRules(CliOptions options)
    {
        if (options.Accept) throw new C4GenException("--rules нельзя совмещать с --accept.");
        var root = C4GenEngine.RootOf(EngineOptionsOf(options, check: true));
        var (config, _) = C4GenEngine.LoadConfig(options.ConfigPath, root);
        foreach (var rule in QualityRules.ForProfile(config, root))
        {
            var level = config.Quality.Rules.GetValueOrDefault(rule.Id, rule.DefaultSeverity.ToString());
            Console.WriteLine($"{rule.Id}  {level}  {rule.Category} · {rule.Title}");
        }
        return 0;
    }
}
