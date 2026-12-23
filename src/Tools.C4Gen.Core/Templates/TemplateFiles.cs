using System.IO.Enumeration;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Templates;

internal static class TemplateFiles
{
    // Один обход на профиль. Не спускаемся в служебные папки и ссылки даже при маске **/*.
    internal static IEnumerable<string> Enumerate(string root, CancellationToken ct)
    {
        var files = new FileSystemEnumerable<string>(root,
            (ref FileSystemEntry entry) => Path.GetRelativePath(root, entry.ToFullPath()).Replace('\\', '/'),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                ct.ThrowIfCancellationRequested();
                return entry.FileName is not ("bin" or "obj" or "node_modules" or ".git");
            },
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
        };
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            yield return file;
        }
    }

    internal static bool Matches(ScriptApplies applies, string relative) =>
        applies.Files.Any(mask => RuleGlob.IsMatch(relative, mask)) &&
        !applies.Except.Any(mask => RuleGlob.IsMatch(relative, mask));
}
