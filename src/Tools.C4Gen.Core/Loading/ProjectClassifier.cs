using Tools.C4Gen.Model;

namespace Tools.C4Gen.Loading;

internal sealed record BuildProps(bool IsTest, bool IsAspireHost, bool IsWeb, bool IsWorker, string OutputType);

internal static class ProjectClassifier
{
    private static readonly string[] TestPackages =
        ["Microsoft.NET.Test.Sdk", "xunit", "xunit.v3", "NUnit", "MSTest", "MSTest.TestFramework", "TUnit"];

    private static readonly string[] TestSuffixes =
        [".Tests", ".Test", ".UnitTests", ".IntegrationTests", ".FunctionalTests", ".ArchitectureTests", ".Benchmarks"];

    public static ProjectKind Classify(ProjectInfo info, BuildProps props)
    {
        if (info.C4("C4Kind") is { } forced && Enum.TryParse<ProjectKind>(forced, ignoreCase: true, out var kind))
            return kind;

        if (info.FullPath.EndsWith(".esproj", StringComparison.OrdinalIgnoreCase))
            return ProjectKind.Spa;

        if (props.IsTest
            || info.Packages.Any(p => TestPackages.Any(t => p.Equals(t, StringComparison.OrdinalIgnoreCase)))
            || TestSuffixes.Any(s => info.Name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            return ProjectKind.Test;

        if (props.IsAspireHost || info.Packages.Any(p => p.StartsWith("Aspire.Hosting.AppHost", StringComparison.OrdinalIgnoreCase)))
            return ProjectKind.AppHost;

        if (props.IsWeb) return ProjectKind.WebApi;
        if (props.IsWorker) return ProjectKind.Worker;

        if (props.OutputType.Equals("Exe", StringComparison.OrdinalIgnoreCase) ||
            props.OutputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase))
            return ProjectKind.Console;

        return ProjectKind.Library;
    }

    public static bool IsTrue(string? value) => string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
}
