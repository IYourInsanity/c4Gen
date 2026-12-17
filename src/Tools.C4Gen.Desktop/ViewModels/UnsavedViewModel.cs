using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>
/// Одно несохранённое изменение в полосе состояния (0.7.17): файл, место в окне (раздел, раздел формы или id анализатора, ключ
/// строки) и строка для «Что изменится». У c4gen.json строится из <see cref="Tools.C4Gen.Config.ConfigChange"/> — пути по ключам.
/// </summary>
/// <param name="Place">Место для людей: «Настройки › Элементы», «Качество», «Анализаторы › node», «Справочники › Виды ресурсов».</param>
/// <param name="Section">Раздел формы «Настроек» (по нему — переход) или id анализатора.</param>
/// <param name="Key">Ключ строки (id записи, вида) — переход к ней.</param>
public sealed record UnsavedChange(string File, NavPage Page, string Place, string Text, string? Section = null, string? Key = null)
{
    /// <summary>Строка куска в файле (с 1); 0 — куска нет.</summary>
    public int Line { get; init; }

    /// <summary>Строки файла до записи (0.7.9); null — куска нет (сырой JSON, новый файл, другой источник).</summary>
    public string? Before { get; init; }

    /// <summary>Те же строки после записи.</summary>
    public string? After { get; init; }

    /// <summary>«Вернуть» один ключ: null — вернули, иначе — почему нет; null — у изменения нет возврата.</summary>
    public Func<string?>? Revert { get; init; }

    /// <summary>Правка снаружи (v53), по которой с моей правкой спор: при сохранении выбирается «моё / снаружи».</summary>
    public bool IsConflict { get; init; }

    public bool HasFragment => Before is not null || After is not null;

    public bool CanRevert => Revert is not null;

    /// <summary>«строка 16» над куском.</summary>
    public string LineText => Line > 0 ? $"строка {Line}" : "";

    /// <summary>Строки «до» с «−» (пусто — строк не было).</summary>
    public string BeforeText => Prefixed(Before, "− ");

    /// <summary>Строки «после» с «+» (пусто — строки ушли).</summary>
    public string AfterText => Prefixed(After, "+ ");

    public bool HasBefore => !string.IsNullOrEmpty(Before);

    public bool HasAfter => !string.IsNullOrEmpty(After);

    private static string Prefixed(string? lines, string mark) =>
        string.IsNullOrEmpty(lines) ? "" : string.Join(Environment.NewLine, lines.Split('\n').Select(l => mark + l.TrimEnd('\r')));
}

/// <summary>Ошибка, с которой источник не сохранится (итог проверки в полосе): сырой JSON не читается, плохой id вида.</summary>
public sealed record UnsavedProblem(string Text, NavPage Page, string? Section = null)
{
    /// <summary>Останавливает «Сохранить» всех источников; false — предупреждение (точечно не запишется — есть «Записать целиком»).</summary>
    public bool Blocks { get; init; } = true;

    /// <summary>Итог проверки ссылок (0.7.7): одна запись на файл; не блокирует, но «Сохранить» с ошибками спрашивает.</summary>
    public bool IsLinks { get; init; }

    /// <summary>Сколько ошибок и предупреждений ссылок за этой записью.</summary>
    public int Errors { get; init; }

    public int Warnings { get; init; }

    /// <summary>Ключ записи, к которой ведёт «Показать» (id; у записи без id — «#номер»).</summary>
    public string? Key { get; init; }

    /// <summary>Кнопка рядом с итогом проверки («Записать целиком»); null — кнопки нет.</summary>
    public string? ActionText { get; init; }

    public Action? Action { get; init; }
}

/// <summary>Изменения одного файла в одном месте окна — группа в «Что изменится».</summary>
public sealed record UnsavedGroup(string File, string Place, IReadOnlyList<UnsavedChange> Items)
{
    public string Header => $"{File} · {Place}";
}

/// <summary>
/// Источник несохранённого: редактор c4gen.json, «Справочники» (свой файл), текст правила Lua. Полоса сохраняет все источники
/// разом. У c4gen.json есть ещё состояние «файл изменён снаружи» (v53): плашка в той же полосе и группа «Изменено снаружи»
/// в «Что изменится»; у остальных источников его нет.
/// </summary>
public interface IUnsavedSource
{
    /// <summary>Имя файла для полосы: «c4gen.json», «resource-kinds.json», «grpc.lua».</summary>
    string FileName { get; }

    IReadOnlyList<UnsavedChange> Changes { get; }

    /// <summary>Ошибки, с которыми источник не сохранится; показываются в полосе, даже если изменений нет.</summary>
    IReadOnlyList<UnsavedProblem> Problems { get; }

    /// <summary>Пересчитать сейчас, не дожидаясь паузы после правки (перед сохранением, запуском и вопросами).</summary>
    void Refresh();

    /// <summary>Записать; null — записано, иначе — почему нет.</summary>
    string? Save();

    /// <summary>Вернуть к файлу на диске («Перечитать»).</summary>
    void Revert();

    /// <summary>Изменения или ошибки пересчитаны.</summary>
    event Action? Changed;

    /// <summary>Файл изменили снаружи, а в окне есть несохранённое: строка для полосы («c4gen.json изменён снаружи…»); null — не менялся.</summary>
    string? ExternalNote => null;

    /// <summary>Что изменили снаружи — строки группы «Изменено снаружи» в «Что изменится»; пусто — файл не читается или правок в ключах нет.</summary>
    IReadOnlyList<UnsavedChange> ExternalChanges => [];
}

/// <summary>
/// Полоса состояния внизу окна (0.7.17): несохранённое со всех источников, итог проверки, «Что изменится», «Сохранить»,
/// «Сохранить и сгенерировать». Точки у пунктов левой панели ставит она; точки у разделов формы и строк — сами источники.
/// </summary>
public sealed partial class UnsavedViewModel : ObservableObject
{
    private readonly IReadOnlyList<IUnsavedSource> sources;
    private readonly NavigationViewModel nav;
    private readonly Action<UnsavedChange> reveal;
    private readonly Action<UnsavedProblem> revealProblem;
    private readonly Func<Task> generate;
    private readonly Action<string> notify;

    public UnsavedViewModel(IReadOnlyList<IUnsavedSource> sources, NavigationViewModel nav, Action<UnsavedChange> reveal,
        Action<UnsavedProblem> revealProblem, Func<Task> generate, Action<string> notify)
    {
        this.sources = sources;
        this.nav = nav;
        this.reveal = reveal;
        this.revealProblem = revealProblem;
        this.generate = generate;
        this.notify = notify;
        foreach (var source in sources) source.Changed += Update;
        Update();
    }

    /// <summary>Все изменения всех источников.</summary>
    public IReadOnlyList<UnsavedChange> All { get; private set; } = [];

    public IReadOnlyList<UnsavedProblem> Problems { get; private set; } = [];

    public IReadOnlyList<UnsavedGroup> Groups { get; private set; } = [];

    public bool HasChanges => All.Count > 0;
    public bool HasProblems => Problems.Count > 0;

    /// <summary>«c4gen.json изменён снаружи: 2 ключа» — файл правили, пока в окне открыта форма (v53); пусто — не правили.</summary>
    public string ExternalText { get; private set; } = "";

    public bool HasExternal => ExternalText.Length > 0;

    /// <summary>Полоса видна: есть несохранённое, ошибки или файл изменён снаружи.</summary>
    public bool IsVisible => HasChanges || HasProblems || HasExternal;

    /// <summary>«● 4 изменения не сохранены · c4gen.json, resource-kinds.json».</summary>
    public string Summary => HasChanges
        ? $"{Plural(All.Count, "изменение", "изменения", "изменений")} не {(All.Count == 1 ? "сохранено" : "сохранены")} · " +
          string.Join(", ", All.Select(c => c.File).Distinct(StringComparer.OrdinalIgnoreCase))
        : "";

    /// <summary>«1 ошибка, 3 предупреждения»: итог проверки — ошибки записи и места со ссылками (0.7.7).</summary>
    public string ProblemsText
    {
        get
        {
            if (!HasProblems) return "";
            var errors = Problems.Count(p => !p.IsLinks) + Problems.Where(p => p.IsLinks).Sum(p => p.Errors);
            var warnings = Problems.Where(p => p.IsLinks).Sum(p => p.Warnings);
            var parts = new List<string>();
            if (errors > 0) parts.Add(Plural(errors, "ошибка", "ошибки", "ошибок"));
            if (warnings > 0) parts.Add(Plural(warnings, "предупреждение", "предупреждения", "предупреждений"));
            return string.Join(", ", parts);
        }
    }

    public string ProblemsTooltip => string.Join(Environment.NewLine, Problems.Select(p => p.Text));

    /// <summary>Действие первой ошибки с кнопкой («Записать целиком»); null — кнопки нет.</summary>
    public UnsavedProblem? ActionProblem => Problems.FirstOrDefault(p => p.Action is not null);

    public bool HasProblemAction => ActionProblem is not null;

    /// <summary>Раскрыта панель «Что изменится» над полосой.</summary>
    [ObservableProperty]
    private bool showDetails;

    /// <summary>Действие о несохранённом (что после «Сохранить»): пишется в журнал окна.</summary>
    public event Action<string>? Logged;

    /// <summary>Изменения изменились (точки строк вне источников: список «Анализаторов»).</summary>
    public event Action? Updated;

    private void Update()
    {
        All = sources.SelectMany(s => s.Changes).ToList();
        Problems = sources.SelectMany(s => s.Problems).ToList();
        var groups = All.GroupBy(c => (c.File, c.Place)).Select(g => new UnsavedGroup(g.Key.File, g.Key.Place, g.ToList())).ToList();
        // правки снаружи — своей группой в конце «Что изменится»: строки ведут к полю, спорные помечены
        foreach (var source in sources.Where(s => s.ExternalNote is not null && s.ExternalChanges.Count > 0))
            groups.Add(new UnsavedGroup(source.FileName, "Изменено снаружи", source.ExternalChanges));
        Groups = groups;
        ExternalText = string.Join(" · ", sources.Select(s => s.ExternalNote).OfType<string>());
        foreach (var item in nav.Items) item.HasChanges = All.Any(c => c.Page == item.Page);
        if (!HasChanges && !HasExternal) ShowDetails = false;
        OnPropertyChanged(string.Empty);
        SaveCommand.NotifyCanExecuteChanged();
        SaveAndGenerateCommand.NotifyCanExecuteChanged();
        Updated?.Invoke();
    }

    /// <summary>Пересчитать все источники сейчас.</summary>
    public void Refresh()
    {
        foreach (var source in sources) source.Refresh();
        Update();
    }

    /// <summary>
    /// Сохранить все источники: сначала проверка всех (ошибка — не пишется ничего), потом запись. true — всё записано или
    /// нечего записывать.
    /// </summary>
    /// <param name="confirmLinks">Есть ошибки ссылок — спросить «Сохранить с ошибками?» (кнопка «Сохранить», Ctrl+S); F5 сохраняет молча.</param>
    public bool SaveAll(bool confirmLinks = false)
    {
        Refresh();
        if (!HasChanges) return true;
        var blocking = sources.Where(s => s.Changes.Count > 0).SelectMany(s => s.Problems).Where(p => p.Blocks).ToList();
        if (blocking.Count > 0)
        {
            notify("Не сохранено: " + blocking[0].Text + (blocking.Count > 1 ? $" (и ещё {blocking.Count - 1})" : ""));
            return false;
        }
        if (confirmLinks)
        {
            var links = sources.Where(s => s.Changes.Count > 0).SelectMany(s => s.Problems).Where(p => p.IsLinks && p.Errors > 0).ToList();
            if (links.Count > 0)
            {
                var answer = MessageBox.Show(
                    $"Сохранить с ошибками?\n{Plural(links.Sum(p => p.Errors), "ошибка", "ошибки", "ошибок")} в ссылках: генерация нарисует не то.\n\n" +
                    "«Да» — сохранить как есть. «Нет» — показать ошибки.", "c4gen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                {
                    revealProblem(links[0]);
                    return false;
                }
            }
        }
        var ok = true;
        foreach (var source in sources.Where(s => s.Changes.Count > 0).ToList())
        {
            var count = source.Changes.Count;
            if (source.Save() is { } error)
            {
                notify($"{source.FileName}: не сохранено — {error}");
                ok = false;
            }
            else Logged?.Invoke($"Сохранено: {source.FileName} ({Plural(count, "изменение", "изменения", "изменений")})");
        }
        Update();
        return ok;
    }

    private bool CanSave() => HasChanges;

    /// <summary>«Сохранить» и Ctrl+S окна.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save() => SaveAll(confirmLinks: true);

    /// <summary>Сохранить и сгенерировать — то же делает F5 при несохранённом.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAndGenerateAsync() => generate();

    [RelayCommand]
    private void ToggleDetails() => ShowDetails = (HasChanges || HasExternal) && !ShowDetails;

    /// <summary>Строка «Что изменится» → поле, к которому она относится.</summary>
    [RelayCommand]
    private void Open(UnsavedChange? change)
    {
        if (change is not null) reveal(change);
    }

    /// <summary>«Вернуть» у строки «Что изменится»: один ключ — как в сохранённом (0.7.9, решение 17.12).</summary>
    [RelayCommand]
    private void RevertChange(UnsavedChange? change)
    {
        if (change?.Revert is not { } revert) return;
        if (revert() is { } problem) notify($"{change.File}: не вернуть — {problem}");
        else Logged?.Invoke($"Возвращено: {change.Text}");
        Refresh();
    }

    /// <summary>Кнопка у итога проверки («Записать целиком»).</summary>
    [RelayCommand]
    private void RunProblemAction()
    {
        ActionProblem?.Action?.Invoke();
        Refresh();
    }

    /// <summary>«Показать» у итога проверки — к первой ошибке.</summary>
    [RelayCommand]
    private void ShowProblem()
    {
        if (Problems.FirstOrDefault() is { } problem) revealProblem(problem);
    }

    /// <summary>
    /// Перед тем как выбросить несохранённое (смена профиля, закрытие окна, мастер на открытом профиле): «Сохранить / Не
    /// сохранять / Отмена». false — отмена или сохранить не удалось.
    /// </summary>
    public bool Confirm(string what)
    {
        Refresh();
        if (!HasChanges) return true;
        var answer = MessageBox.Show($"{Summary}.\nСохранить перед тем, как {what}?\n«Нет» — изменения пропадут.", "c4gen",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return answer switch
        {
            MessageBoxResult.Yes => SaveAll(),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    /// <summary>«4 изменения», «1 ошибка», «5 ошибок».</summary>
    public static string Plural(int n, string one, string few, string many)
    {
        var mod100 = n % 100;
        var mod10 = n % 10;
        var word = mod100 is >= 11 and <= 14 ? many : mod10 == 1 ? one : mod10 is >= 2 and <= 4 ? few : many;
        return $"{n} {word}";
    }
}
