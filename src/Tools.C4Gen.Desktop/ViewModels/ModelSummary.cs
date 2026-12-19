using System.IO;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

public sealed class ModelSummary
{
    private const int FileLimit = 30;

    public ModelSummary(GenerateResult result, bool check)
    {
        int count = result.Changes.Count;
        IsStale = check && !result.UpToDate;
        Status = check
            ? (IsStale ? $"Модель устарела · изменится файлов: {count}" : "Модель актуальна.")
            : (result.UpToDate ? "Изменений в модели нет." : $"Изменено файлов: {count}");
        if (result.Environment is { } environment)
            Status += $" · Окружение: {(environment.Length == 0 ? "без приоритета" : environment)}";
        FilesTitle = check ? "Что изменится" : "Изменённые файлы";
        FileCount = count > FileLimit ? $"Первые {FileLimit} из {count}" : $"{count} из {count}";
        Files = count == 0 ? "Нет изменений." : string.Join(Environment.NewLine, result.Changes.Take(FileLimit));
        Root = result.RootDir;
        Config = result.ConfigPath ?? "нет (умолчания)";
        Output = result.OutputDir;
        Solutions = Join(result.Solutions.Select(path => Path.GetFileName(path) ?? ""));
        Elements = $"{result.Elements.Count} всего";
        Kinds = Join(result.Relations.GroupBy(x => x.KindText).OrderBy(g => g.Key)
            .Select(g => $"{g.Key} {g.Count()}"));
        Sources = Join(result.Sources.Select(pair => $"{pair.Key} {pair.Value}"));
        Cache = $"{result.CacheHits} из кэша, {result.CacheMisses} разобрано";
    }

    private static string Join(IEnumerable<string> values) => string.Join(" · ", values.DefaultIfEmpty("—"));

    public string Status { get; }
    public bool IsStale { get; }
    public string FilesTitle { get; }
    public string FileCount { get; }
    public string Files { get; }
    public string Root { get; }
    public string Config { get; }
    public string Output { get; }
    public string Solutions { get; }
    public string Elements { get; }
    public string Kinds { get; }
    public string Sources { get; }
    public string Cache { get; }
}
