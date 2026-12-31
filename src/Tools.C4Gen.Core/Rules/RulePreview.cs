using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Rules;

/// <summary>Сравнение итоговых моделей в памяти. Снимки истории на диск не попадают.</summary>
public static class RulePreview
{
    public static (string RootDir, RulesRun? Report, ModelDiffResult? Diff) Check(
        EngineOptions options, RuleFile? draft, bool all,
        IProgress<EngineProgress>? progress = null, CancellationToken ct = default, RuleFile? structure = null)
    {
        var root = C4GenEngine.RootOf(options);
        var (config, path) = C4GenEngine.LoadConfig(options.ConfigPath, root);
        if (!config.Rules.Enabled) throw new C4GenException("Правила выключены в сохранённом конфиге (rules.enabled).");
        var dir = path is null ? root : Path.GetDirectoryName(Path.GetFullPath(path))!;
        var files = new List<RuleFile>();
        var listed = RuleRunner.ListFiles(config.Rules, dir, root);
        if (!all && draft is not null)
        {
            var selectedFile = listed.FirstOrDefault(f => string.Equals(f.Name, draft.Name, StringComparison.OrdinalIgnoreCase))
                ?? throw new C4GenException("Файл не найден по сохранённым маскам rules.files. Проверьте путь и конфиг.");
            var header = ScriptHeaderReader.Read(draft.Name, draft.Code);
            if (header.Problems.Count > 0 || header.Header.Type != ScriptType.Model)
            {
                ct.ThrowIfCancellationRequested();
                var item = new RuleFileResult { Name = selectedFile.Name };
                if (header.Problems.FirstOrDefault() is { } problem)
                    item.Error = $"{draft.Name}:{problem.Line}: {problem.Message}";
                else if (header.Header.Type == ScriptType.Library)
                    RuleHost.CheckLibrary(draft, item);
                else
                {
                    // Тип черновика может отличаться от сохранённого. Нужны факты даже без активных проверок.
                    RuleSnapshot Collect() =>
                        C4GenEngine.Run(options with { Check = true, PreviewFiles = [], PreviewQuality = true }, progress, ct)
                            .QualitySnapshot ?? throw new C4GenException("Не удалось собрать факты.");
                    Templates.TemplateQuality.Preview(config, root, selectedFile with { Header = header.Header, Problems = [] },
                        draft, structure, Collect, item, ct);
                }
                return (root, new RulesRun(new RuleSnapshot()) { Files = { item } }, null);
            }
        }
        foreach (var file in listed)
        {
            ct.ThrowIfCancellationRequested();
            var current = string.Equals(file.Name, draft?.Name, StringComparison.OrdinalIgnoreCase);
            var code = current ? draft!.Code : File.ReadAllText(file.FullPath);
            // у черновика действуют метаданные из редактора, а не с диска
            var read = ScriptHeaderReader.Read(file.Name, code);
            if (read.Problems.Count == 0 && read.Header.Type != ScriptType.Model)
                continue;
            if (!read.Header.Enabled && (all || !current)) continue;
            files.Add(new RuleFile(file.Name, code));
        }
        var selected = files.FirstOrDefault(f => string.Equals(f.Name, draft?.Name, StringComparison.OrdinalIgnoreCase));
        if (!all && selected is null)
            throw new C4GenException("Файл не найден по сохранённым маскам rules.files. Проверьте путь и конфиг.");
        var preview = Run(options, files, all ? null : selected?.Name, progress, ct);
        return (preview.Result.RootDir, preview.Report, preview.Diff);
    }

    /// <summary>Два независимых прохода нужны уже для override до построения модели.</summary>
    private static (EngineResult Result, RulesRun? Report, ModelDiffResult? Diff) Run(
        EngineOptions options, IReadOnlyList<RuleFile> files, string? selected,
        IProgress<EngineProgress>? progress = null, CancellationToken ct = default)
    {
        RulesRun? report = null;
        var check = options with { Check = true, PreviewFiles = files, RulesReport = r => report = r };
        var result = C4GenEngine.Run(check, progress, ct);
        var file = report?.Files.FirstOrDefault(f => f.Name == selected);
        if (file is null || (file.Error is not null && !file.EmptyOverride))
            return (result, report, null);

        ct.ThrowIfCancellationRequested();
        var baseline = C4GenEngine.Run(check with
        {
            PreviewFiles = files.Where(f => f.Name != selected).ToArray(),
            RulesReport = null,
        }, progress, ct);
        return (result, report, Compare(baseline.Model, result.Model));
    }

    public static ModelDiffResult Compare(C4Model before, C4Model after)
    {
        var diff = ModelDiff.Compare(SnapshotStore.Create(before, []), SnapshotStore.Create(after, []));
        // Снимки истории не содержат полей, которые меняют tag и describe.
        var old = before.AllElements().ToDictionary(e => e.Fqn);
        foreach (var e in after.AllElements())
        {
            if (!old.TryGetValue(e.Fqn, out var previous)) continue;
            var details = new List<string>();
            if (previous.Description != e.Description)
                details.Add($"описание: «{previous.Description}» → «{e.Description}»");
            details.AddRange(e.Tags.Except(previous.Tags).Select(t => "+#" + t));
            details.AddRange(previous.Tags.Except(e.Tags).Select(t => "−#" + t));
            if (details.Count > 0)
                diff.Elements.Add(new ElementChange(ChangeKind.Changed, e.Fqn, e.Title, string.Join(" · ", details)));
        }
        return diff;
    }
}
