using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Строка дерева скриптов: папка, группа или файл. Сравнение по значению — дерево не перерисовывается без нужды.</summary>
public sealed record RuleTreeRow(string Key, string Title, int Depth, bool IsExpanded, int Count, bool HasError, RuleFileRow? File, int Line, string LineText, string Query, bool InStructure = false)
{
    public bool IsFolder => File is null;
    public bool HasLine => Line > 0;
    /// <summary>Папка строки от папки правил: сама папка или та, где лежит файл. Для групп по типу и меткам — пусто.</summary>
    public string Folder => File?.Label is { } label ? (label.Contains('/') ? label[..label.LastIndexOf('/')] : "")
        : Key.StartsWith("Folder:", StringComparison.Ordinal) ? Key["Folder:".Length..] : "";
    public string LineHint => InStructure ? $"Строка {Line} структуры" : $"Строка {Line}";
    public Thickness Indent => new(Depth * 14, 0, 0, 0);
    public string Arrow => IsExpanded ? "▾" : "▸";
}

/// <summary>Дерево, поиск, фильтры и полоса свойств скрипта (v79, макет 31). Логика — в <see cref="ScriptTree"/> и <see cref="ScriptHeaderWriter"/>.</summary>
public sealed partial class RulesViewModel
{
    private readonly HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> groupKeys = [];

    public static IReadOnlyList<string> GroupTitles { get; } = ["По папкам", "По типу", "По запуску", "По меткам"];
    public static IReadOnlyList<string> StateTitles { get; } = ["Любое состояние", "Выключенные", "С замечаниями"];
    public static IReadOnlyList<string> TypeNames { get; } = Enum.GetValues<ScriptType>().Select(t => ScriptTree.TypeTitle(t)).ToArray();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingFound))]
    private IReadOnlyList<RuleTreeRow> rows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearch))]
    private string search = "";

    /// <summary>0 — все типы, дальше по порядку <see cref="ScriptType"/>.</summary>
    [ObservableProperty]
    private int typeIndex;

    [ObservableProperty]
    private int groupIndex;

    [ObservableProperty]
    private int stateIndex;

    /// <summary>«Все 7», «Модель 4», … — подписи фильтра по типу.</summary>
    [ObservableProperty]
    private string[] typeTitles = ["Все", .. TypeNames];

    [ObservableProperty]
    private string shownText = "";

    [ObservableProperty]
    private string offText = "";

    [ObservableProperty]
    private string collapseText = "Свернуть все";

    public bool HasSearch => Search.Length > 0;
    public bool NothingFound => HasFiles && Rows.Count == 0;

    partial void OnSearchChanged(string value)
    {
        UpdateTree(keep: false);
        // совпадение в открытом скрипте видно и в редакторе
        if (selectedRow is { File: not null, HasLine: true }) ShowLine(selectedRow.Line, false, selectedRow.InStructure);
    }

    partial void OnTypeIndexChanged(int value) => UpdateTree(keep: false);
    partial void OnStateIndexChanged(int value) => UpdateTree(keep: false);
    partial void OnGroupIndexChanged(int value) => UpdateTree(keep: false);

    private RuleTreeRow? selectedRow;
    private bool selecting;

    /// <summary>Выделенная строка. Папка выделяется, но открытый файл не меняет.</summary>
    public RuleTreeRow? SelectedRow
    {
        get => selectedRow;
        set
        {
            // при замене строк список сам сбрасывает выделение — открытый файл это не закрывает
            if (value is null || value == selectedRow) return;
            selectedRow = value;
            selecting = true;
            try
            {
                if (value.File is { } file) SelectedFile = file;
            }
            finally
            {
                selecting = false;
            }
            OnPropertyChanged();
            if (value is { File: not null, HasLine: true }) ShowLine(value.Line, false, value.InStructure);
        }
    }

    /// <summary>Пересобрать дерево.</summary>
    /// <param name="keep">Правка, а не смена фильтра: видимый открытый скрипт не исчезает, даже если перестал подходить.</param>
    private void UpdateTree(bool keep)
    {
        if (selecting)
        {
            // список сейчас меняет выделение: строки заменяются после него
            Application.Current?.Dispatcher.InvokeAsync(() => UpdateTree(keep));
            return;
        }
        var items = Files.Select(f => new ScriptItem(f.Label, f.Header, f.Code, f.Tone switch
        {
            "error" => ScriptIssue.Error,
            "empty" => ScriptIssue.Warning,
            _ => ScriptIssue.None,
        }, f.Structure)).ToList();
        var query = new ScriptQuery(Search, TypeIndex > 0 ? (ScriptType)(TypeIndex - 1) : null, (ScriptState)Math.Max(0, StateIndex), (ScriptGroup)Math.Max(0, GroupIndex));
        var current = SelectedFile;
        var shown = keep && current is not null && Rows.Any(r => r.File is { } f && string.Equals(f.FullPath, current.FullPath, StringComparison.OrdinalIgnoreCase));
        var tree = ScriptTree.Build(items, query, collapsed, shown ? current!.Label : null);
        var files = items.Zip(Files).ToDictionary(p => p.First, p => p.Second, ReferenceEqualityComparer.Instance);
        var next = tree.Rows.Select(r => new RuleTreeRow(r.Key, r.Title, r.Depth, r.Expanded, r.Count, r.HasError,
            r.Item is null ? null : files[r.Item], r.Line, r.LineText, Search.Trim(), r.InStructure)).ToList();
        groupKeys = tree.Groups;

        var titles = TypeNames.Select((name, i) => $"{name} {Files.Count(f => (int)f.Type == i)}").Prepend($"Все {Files.Count}").ToArray();
        if (!titles.SequenceEqual(TypeTitles)) TypeTitles = titles;
        ShownText = tree.Shown == Files.Count ? $"Скриптов {Files.Count}" : $"Показано {tree.Shown} из {Files.Count}";
        OffText = $"выключено {Files.Count(f => !f.Enabled)}";

        CollapseText = groupKeys.Count > 0 && !next.Any(r => r is { IsFolder: true, IsExpanded: true }) ? "Развернуть все" : "Свернуть все";

        IsUpdatingTree = true;
        if (!next.SequenceEqual(Rows)) Rows = next;
        else OnPropertyChanged(nameof(NothingFound));
        // та же строка, иначе любая строка открытого файла; папка остаётся выделенной
        var same = Rows.FirstOrDefault(r => r.Key == selectedRow?.Key && (r.IsFolder || r.File == SelectedFile));
        selectedRow = same ?? Rows.FirstOrDefault(r => r.File is not null && r.File == SelectedFile);
        OnPropertyChanged(nameof(SelectedRow));
        IsUpdatingTree = false;
        // скрытое фильтром или папкой выделение не действует: группой меняется только то, что видно
        PickedKeys = PickedKeys.Where(k => Rows.Any(r => r.Key == k)).ToHashSet();
        TreeUpdated?.Invoke();
    }

    /// <summary>Первый файл в порядке дерева.</summary>
    private RuleFileRow? FirstFile()
    {
        UpdateTree(keep: false);
        return Rows.FirstOrDefault(r => r.File is not null)?.File ?? Files.FirstOrDefault();
    }

    /// <summary>Открыть файл так, чтобы он был виден в дереве: снять мешающие фильтры, раскрыть папки.</summary>
    private void Reveal(RuleFileRow? file)
    {
        if (file is null) return;
        selectedRow = null;
        SelectedFile = file;
        if (SelectedFile != file) return;
        UpdateTree(keep: true);
        if (Rows.Any(r => r.File == file)) return;
        if (GroupIndex == (int)ScriptGroup.Folder) collapsed.ExceptWith(ScriptTree.FoldersOf(file.Label));
        else collapsed.Clear();
        UpdateTree(keep: false);
        if (!Rows.Any(r => r.File == file)) ClearFilters();
    }

    [RelayCommand]
    private void ClearSearch() => Search = "";

    [RelayCommand]
    private void ClearFilters()
    {
        Search = "";
        TypeIndex = 0;
        StateIndex = 0;
    }

    [RelayCommand]
    private void ToggleFolder(RuleTreeRow? row)
    {
        // при поиске папки раскрыты всегда
        if (row is not { IsFolder: true } || Search.Trim().Length > 0) return;
        if (!collapsed.Remove(row.Key)) collapsed.Add(row.Key);
        UpdateTree(keep: false);
    }

    [RelayCommand]
    private void CollapseAll()
    {
        if (Rows.Any(r => r is { IsFolder: true, IsExpanded: true })) collapsed.UnionWith(groupKeys);
        else collapsed.Clear();
        UpdateTree(keep: false);
    }

    // ================================================================== свойства: поля меняют блок script в тексте

    /// <summary>Поле, которое сейчас набирают: его текст не заменяется нормализованным.</summary>
    private string? editing;
    private string scriptTitle = "";
    private string scriptTags = "";
    private string scriptMasks = "";

    /// <summary>Блок script разобран или его нет: поля можно править.</summary>
    public bool CanEditHeader => SelectedFile is { Read.Broken: false };
    public bool TypeKnown => SelectedFile is { Read: { Broken: false, UnknownType: false } };

    public string ScriptTitle
    {
        get => scriptTitle;
        set => EditField(ref scriptTitle, value, nameof(ScriptTitle), code => ScriptHeaderWriter.SetTitle(code, value));
    }

    public string ScriptTags
    {
        get => scriptTags;
        set => EditField(ref scriptTags, value, nameof(ScriptTags), code => ScriptHeaderWriter.SetTags(code, ScriptHeaderWriter.Split(value)));
    }

    public string ScriptMasks
    {
        get => scriptMasks;
        set => EditField(ref scriptMasks, value, nameof(ScriptMasks), code => ScriptHeaderWriter.SetFiles(code, ScriptHeaderWriter.SplitMasks(value)));
    }

    /// <summary>−1 — тип в файле неизвестен.</summary>
    public int ScriptTypeIndex
    {
        get => TypeKnown ? (int)SelectedFile!.Type : -1;
        set
        {
            if (value >= 0 && value != ScriptTypeIndex) EditHeader(code => ScriptHeaderWriter.SetType(code, (ScriptType)value));
        }
    }

    public bool CanGenerate => TypeKnown && ScriptHeaderReader.Allowed(SelectedFile!.Type).HasFlag(ScriptRun.Generate);
    public bool CanAnalyze => TypeKnown && ScriptHeaderReader.Allowed(SelectedFile!.Type).HasFlag(ScriptRun.Analyze);
    public bool RunsGenerate => Runs(ScriptRun.Generate);
    public bool RunsAnalyze => Runs(ScriptRun.Analyze);
    public bool ShowFiles => TypeKnown && SelectedFile!.Type is ScriptType.Check or ScriptType.Template;
    public string RunHint => !TypeKnown ? "" : SelectedFile!.Type == ScriptType.Library ? "сам не запускается, подключается через use"
        : !SelectedFile.Header.Enabled ? "выключен, только вручную" : "";
    public bool HasHeaderProblem => SelectedFile?.Problem is not null;
    public string HeaderProblem => SelectedFile?.Problem is { } p ? $"Строка {p.Line}: {p.Message} Скрипт не выполняется, пока ошибка не исправлена." : "";

    private bool Runs(ScriptRun run) => SelectedFile is { Header: { Enabled: true } header } && header.Run.HasFlag(run);

    [RelayCommand]
    private void ToggleRun(ScriptRun run)
    {
        EditHeader(code => ScriptHeaderWriter.ToggleRun(code, run));
        ShowHeader(); // чип уже переключился сам: вернуть его к метаданным
    }

    [RelayCommand]
    private void GoToProblem()
    {
        if (SelectedFile?.Problem is { } problem) ShowLine(problem.Line, true);
    }

    private void EditField(ref string field, string value, string name, Func<string, string?> change)
    {
        if (field == value) return;
        field = value;
        editing = name;
        try
        {
            EditHeader(change);
        }
        finally
        {
            editing = null;
        }
        OnPropertyChanged(name);
    }

    private void EditHeader(Func<string, string?> change)
    {
        if (SelectedFile is not null && !IsRunning && change(Text) is { } changed) Text = changed;
    }

    /// <summary>Поля — по метаданным открытого файла.</summary>
    private void ShowHeader()
    {
        var header = SelectedFile?.Header;
        if (editing != nameof(ScriptTitle)) scriptTitle = header?.Title ?? "";
        if (editing != nameof(ScriptTags)) scriptTags = header is null ? "" : string.Join(", ", header.Tags);
        if (editing != nameof(ScriptMasks)) scriptMasks = header?.Applies is { } applies ? string.Join(", ", applies.Files) : "";
        foreach (var name in new[]
                 {
                     nameof(ScriptTitle), nameof(ScriptTags), nameof(ScriptMasks), nameof(ScriptTypeIndex), nameof(CanEditHeader), nameof(TypeKnown),
                     nameof(CanGenerate), nameof(CanAnalyze), nameof(RunsGenerate), nameof(RunsAnalyze), nameof(ShowFiles), nameof(RunHint),
                     nameof(HasHeaderProblem), nameof(HeaderProblem), nameof(IsTemplate),
                 })
            if (name != editing) OnPropertyChanged(name);
    }
}
