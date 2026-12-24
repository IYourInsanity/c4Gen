using System.IO.Enumeration;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Templates;

internal static class TemplateFiles
{
    // Один обход на профиль. Не спускаемся в служебные папки и ссылки даже при маске **/*.
    internal static IEnumerable<string> Enumerate(string root, CancellationToken ct)
        => Enumerate(root, ct, directories: false);

    internal static IEnumerable<string> Enumerate(string root, CancellationToken ct, bool directories)
    {
        static bool Included(ReadOnlySpan<char> name) => name is not ("bin" or "obj" or "node_modules" or ".git");
        var files = new FileSystemEnumerable<string>(root,
            (ref FileSystemEntry entry) => Path.GetRelativePath(root, entry.ToFullPath()).Replace('\\', '/'),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                ct.ThrowIfCancellationRequested();
                return Included(entry.FileName);
            },
            ShouldIncludePredicate = (ref FileSystemEntry entry) => directories
                ? entry.IsDirectory && Included(entry.FileName) : !entry.IsDirectory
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
