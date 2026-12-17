using System.Runtime.CompilerServices;
using Microsoft.Build.Locator;

try
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
}
catch (IOException)
{
    // без консоли (запуск оркестратором) — протокол сам пишет UTF-8
}

// MSBuild из установленного SDK — до первого обращения к типам Microsoft.Build (они в Tools.C4Gen.Core)
if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
return await Entry.RunAsync(args);

internal static class Entry
{
    /// <summary>Отдельный метод: JIT-ится после регистрации MSBuildLocator.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Task<int> RunAsync(string[] args) =>
        Tools.C4Gen.Protocol.AnalyzerHost.RunAsync(new Tools.C4Gen.Orchestration.DotnetAnalyzer(), args);
}
