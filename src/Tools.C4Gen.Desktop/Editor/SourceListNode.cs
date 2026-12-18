using System.Collections;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Orchestration;

namespace Tools.C4Gen.Desktop.Editor;

public sealed record ConventionRow(string Analyzer, SourceDetails Details);

public sealed partial class SourceListNode : ObjectListNode
{
    private readonly EditorContext context;
    private RunLog? log;
    private Action? openAnalyzers;

    [ObservableProperty]
    private int selectedTab;

    public SourceListNode(IList list, string name, string? description, EditorContext ctx)
        : base(list, typeof(SourceConfig), name, description, ctx)
    {
        context = ctx;
        Items.CollectionChanged += (_, _) => RefreshRows();
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(SelectedItem)) return;
            SelectedTab = 0;
            ResetPreview();
        };
    }

    public string Caption => log is null ? "Нет данных последней генерации" : $"Генерация {log.Time:dd.MM.yyyy HH:mm}";
    public IReadOnlyList<ConventionRow> Conventions { get; private set; } = [];
    public bool HasConventions => Conventions.Count > 0;

    public void SetRun(RunLog? run, Action navigate)
    {
        log = run;
        openAnalyzers = navigate;
        Conventions = (run?.Sources ?? []).Where(s => s is { Index: -1 })
            .Select(s => new ConventionRow(s.Analyzer, SourceDetails.From(s))).ToList();
        OnPropertyChanged(nameof(Caption));
        OnPropertyChanged(nameof(Conventions));
        OnPropertyChanged(nameof(HasConventions));
        RefreshRows();
    }

    private void RefreshRows()
    {
        ResetPreview();
        foreach (var item in Items) ItemChanged(item);
    }

    protected override void ItemChanged(ListItemNode item)
    {
        if (item == SelectedItem) ResetPreview();
        item.SourceResult = SourceDetails.For(log, (SourceConfig)item.Item, Items.IndexOf(item));
        item.RefreshHeader();
    }

    [RelayCommand]
    private void OpenAnalyzers() => openAnalyzers?.Invoke();

    private int revision;
    public string? Preview { get; private set; }

    private void ResetPreview()
    {
        revision++;
        Preview = null;
        OnPropertyChanged(nameof(Preview));
    }

    [RelayCommand]
    private async Task PreviewMaskAsync()
    {
        if (SelectedItem?.Item is not SourceConfig source || string.IsNullOrWhiteSpace(source.Path)) return;
        var current = revision;
        var dir = context.ConfigDir;
        var root = context.Root;
        var path = Environment.ExpandEnvironmentVariables(source.Path);
        Preview = "Поиск…";
        OnPropertyChanged(nameof(Preview));
        string result;
        try
        {
            result = await Task.Run(() => MaskPreview.Run(MaskBase.ConfigDir, new[] { path }, dir, root));
        }
        catch (Exception ex)
        {
            result = $"Не удалось проверить маску. {ex.Message}";
        }
        if (current != revision) return;
        Preview = result;
        OnPropertyChanged(nameof(Preview));
    }
}
