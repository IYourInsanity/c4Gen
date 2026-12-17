using Microsoft.Build.Locator;
using Tools.C4Gen.Cli;

try
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
}
catch (IOException)
{
    // нет консоли (запуск из Desktop как worker) — worker пишет в UTF-8 сам
}

var options = CliOptions.Parse(args);
if (options is null)
{
    CliOptions.PrintUsage();
    return 1;
}

// Регистрируем MSBuild из установленного .NET SDK ДО первого обращения к типам Microsoft.Build.
// Поэтому вся работа вынесена в Commands.Run (отдельный метод, JIT-ится уже после регистрации).
if (!MSBuildLocator.IsRegistered)
    MSBuildLocator.RegisterDefaults();

return await Commands.RunAsync(options);
