using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Desktop.Services;
using ConfigLevel = Tools.C4Gen.Config.ConfigLevel;
using ConfigLinks = Tools.C4Gen.Config.ConfigLinks;
using ConfigProblem = Tools.C4Gen.Config.ConfigProblem;
using ConfigReference = Tools.C4Gen.Config.ConfigReference;
using LinkKind = Tools.C4Gen.Config.LinkKind;

namespace Tools.C4Gen.Desktop.Editor;

/// <summary>
/// Редактор конфига без ручной вёрстки форм: дерево узлов строится по классам C4GenConfig
/// ([Description] — подсказка, [Category] — раздел). Узлы пишут прямо в объекты конфига.
/// Новое поле в Core появляется в Desktop само.
/// </summary>
public sealed class EditorContext(Action changed, Func<string> configDir, Func<string> root)
{
    public void Changed() => changed();
    public string ConfigDir => configDir();
    public string Root => root();

    /// <summary>id записей реестра (или ключи проекта) — варианты для ссылок на элементы: uses актора, calls внешней системы.</summary>
    public Func<IReadOnlyList<string>>? ElementIds { get; init; }

    /// <summary>Сработал ли способ поиска записи (номер в find) по последней генерации — строки «Найти по» в карточке (0.7.16).</summary>
    public Func<int, Tools.C4Gen.Engine.FindHit?>? FindHit { get; init; }

    /// <summary>
    /// «Создать запись» у ошибки ссылки (0.7.7): что — «element» (запись реестра с этим id), «service» (запись типа service), «system».
    /// Пользователь остаётся в своём разделе; запись появляется в реестре или «Системах».
    /// </summary>
    public Action<string, string>? CreateRecord { get; init; }

    /// <summary>«Открыть справочник» у ошибки вида: переход на «Справочники».</summary>
    public Action? OpenCatalogs { get; init; }

    /// <summary>
    /// «Переименовать везде» (0.7.18): у записи реестра или системы закончили правку id — запись, что за ним, старый и новый id.
    /// Спрашивает окно редактора, только если на старый id есть ссылки; поле вызывает это при Enter и уходе из поля, а не на каждую букву.
    /// </summary>
    public Action<object, LinkKind, string, string>? IdChanged { get; init; }

    /// <summary>Места, где записан id (блок карточки «На запись ссылаются», 0.7.18).</summary>
    public Func<LinkKind, string, IReadOnlyList<ConfigReference>>? References { get; init; }

    /// <summary>«Перейти» у места ссылки: к записи, где она лежит.</summary>
    public Action<ConfigReference>? OpenReference { get; init; }

    /// <summary>Подсказки пути секции (0.7.30): ключи конфигов последней генерации по тому, что набрано; без значений.</summary>
    public Func<string?, IReadOnlyList<Tools.C4Gen.Engine.ConfigKeyEntry>>? SuggestKeys { get; init; }

    /// <summary>«Проверить способы» (0.7.30): быстрый проход по файлам без генерации для способов записи (Core <c>FindProbe</c>).</summary>
    public Func<IReadOnlyList<Tools.C4Gen.Config.ResourceFind>, Task<IReadOnlyList<Tools.C4Gen.Engine.FindProbeResult>>>? ProbeFinds { get; init; }
}

/// <summary>Строка блока «На запись ссылаются» (0.7.18): где ссылка («актор client — работает через») и переход.</summary>
public sealed class ReferenceRow
{
    public ReferenceRow(ConfigReference reference, Action<ConfigReference>? open)
    {
        Text = reference.Text;
        Place = reference.Place;
        OpenCommand = new RelayCommand(() => open?.Invoke(reference));
    }

    public string Text { get; }

    /// <summary>Путь в c4gen.json («actors[0].uses[0].to») — подсказка к строке.</summary>
    public string Place { get; }

    public IRelayCommand OpenCommand { get; }
}

/// <summary>Выход из ошибки на поле (0.7.7): «похожий id», «создать запись», «открыть справочник».</summary>
public sealed class FieldFix(string title, Action apply)
{
    public string Title { get; } = title;
    public IRelayCommand Command { get; } = new RelayCommand(apply);
}

/// <summary>Скрытое поле со значением (0.7.16): поле не своего типа записи, значение лежит в файле зря — «Очистить».</summary>
public sealed class HiddenField
{
    public HiddenField(string name, string value, Action clear)
    {
        Name = name;
        Text = $"{name}: {value}";
        ClearCommand = new RelayCommand(() =>
        {
            clear();
            Cleared?.Invoke(this);
        });
    }

    public string Name { get; }
    public string Text { get; }
    public IRelayCommand ClearCommand { get; }
    internal event Action<HiddenField>? Cleared;
}

public abstract class ConfigNode(string name, string? description) : ObservableObject
{
    public string Name { get; } = name;
    public string CardLabel => this switch
    {
        ScalarNode { Owner: Tools.C4Gen.Config.SourceConfig } => Name,
        ScalarNode { Owner: Tools.C4Gen.Config.ElementLink, Name: "title" } => "Подпись связи",
        _ => CardLayout.Label(Name),
    };
    public string CardTip => HasDescription ? $"{Name} · {Description}" : Name;
    public string? Description { get; } = description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    /// <summary>Путь ключа в c4gen.json («elements», «actors»); задан у ключей корня, у вложенных — null.</summary>
    public string? JsonPath { get; set; }

    /// <summary>Места проверки ссылок у этого поля (0.7.7): подсветка, текст под полем и выходы.</summary>
    public IReadOnlyList<ConfigProblem> Problems { get; private set; } = [];

    public IReadOnlyList<FieldFix> Fixes { get; private set; } = [];
    public bool HasProblem => Problems.Count > 0;
    public bool HasError => Problems.Any(p => p.Level == ConfigLevel.Error);
    public bool HasWarning => HasProblem && !HasError;
    public bool HasFixes => Fixes.Count > 0;
    public string ProblemText => string.Join(Environment.NewLine, Problems.Select(p => p.Text));

    internal void SetProblems(IReadOnlyList<ConfigProblem> problems)
    {
        if (Problems.Count == problems.Count
            && Problems.Zip(problems).All(x => x.First.Path == x.Second.Path && x.First.Level == x.Second.Level && x.First.Message == x.Second.Message))
            return;
        Problems = problems;
        Fixes = problems.Count == 0 ? [] : BuildFixes(problems);
        OnPropertyChanged(nameof(Problems));
        OnPropertyChanged(nameof(Fixes));
        OnPropertyChanged(nameof(HasProblem));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasWarning));
        OnPropertyChanged(nameof(HasFixes));
        OnPropertyChanged(nameof(ProblemText));
    }

    /// <summary>Выходы из ошибки; у полей, которые умеют их применять (строка), — свои.</summary>
    protected virtual IReadOnlyList<FieldFix> BuildFixes(IReadOnlyList<ConfigProblem> problems) => [];
}

/// <summary>Строка; для перечислимых значений — редактируемый список вариантов.</summary>
public sealed class ScalarNode(object owner, PropertyInfo property, EditorContext ctx, IReadOnlyList<string>? choices)
    : ConfigNode(NodeFactory.DisplayName(property), NodeFactory.DescriptionOf(property))
{
    public IReadOnlyList<string>? Choices { get; } = choices;
    public bool HasChoices => Choices is { Count: > 0 };

    /// <summary>Объект конфига и свойство, которые правит поле, — по ним проверка ссылок находит своё поле (<see cref="LinkMarks"/>).</summary>
    internal object Owner => owner;
    internal string PropertyName => property.Name;

    /// <summary>Выходы из ошибки ссылки: похожие id (подставить), создать запись или систему, открыть справочник видов.</summary>
    protected override IReadOnlyList<FieldFix> BuildFixes(IReadOnlyList<ConfigProblem> problems)
    {
        var fixes = new List<FieldFix>();
        var value = property.GetValue(owner)?.ToString()?.Trim() ?? "";
        void Set(string id)
        {
            property.SetValue(owner, id);
            ctx.Changed();
            OnPropertyChanged(nameof(Text));
        }
        foreach (var problem in problems)
        {
            foreach (var id in problem.Similar)
                fixes.Add(new FieldFix(problem.Rule == ConfigLinks.RuleProjectKey ? $"заменить на {id}" : id, () => Set(id)));
            if (value.Length == 0) continue;
            switch (problem.Rule)
            {
                case ConfigLinks.RuleTarget when ctx.CreateRecord is { } createElement:
                    fixes.Add(new FieldFix($"создать запись {value}", () => createElement("element", value)));
                    break;
                case ConfigLinks.RuleOwner when ctx.CreateRecord is { } createService:
                    fixes.Add(new FieldFix($"создать сервис {value}", () => createService("service", value)));
                    break;
                case ConfigLinks.RuleSourceSystem or ConfigLinks.RuleElementSystem when ctx.CreateRecord is { } createSystem:
                    fixes.Add(new FieldFix($"создать систему {value}", () => createSystem("system", value)));
                    break;
                case ConfigLinks.RuleKind when ctx.OpenCatalogs is { } open:
                    fixes.Add(new FieldFix("открыть справочник видов", open));
                    break;
            }
        }
        return fixes;
    }

    /// <summary>
    /// Чей это id (0.7.18): запись реестра или система — смена спрашивает про ссылки; у остальных строк и у актора (на него не
    /// ссылаются) — null.
    /// </summary>
    private LinkKind? RenameKind => property.Name != nameof(Tools.C4Gen.Config.ElementEntry.Id)
        ? null
        : owner switch
        {
            Tools.C4Gen.Config.ElementEntry => LinkKind.Element,
            Tools.C4Gen.Config.SystemConfig => LinkKind.System,
            _ => (LinkKind?)null,
        };

    /// <summary>id, с которым вошли в поле (0.7.18); null — поле не id или спрашивать некому.</summary>
    private string? idAtEntry;

    /// <summary>Поле получило фокус: запомнить id — сравнивается с тем, что останется, когда правка закончится.</summary>
    public void EditStarted()
    {
        if (RenameKind is null || ctx.IdChanged is null) return;
        idAtEntry = (property.GetValue(owner) as string)?.Trim() ?? "";
    }

    /// <summary>
    /// Правка закончена (Enter или уход из поля), <paramref name="typed"/> — что в поле сейчас: привязка с задержкой могла ещё не
    /// отдать значение. id изменился с тех пор, как вошли в поле, — запись и система спрашивают про ссылки («Переименовать везде»).
    /// </summary>
    public void EditFinished(string? typed)
    {
        if (idAtEntry is not { } before || RenameKind is not { } kind || ctx.IdChanged is not { } ask) return;
        var now = typed?.Trim() ?? "";
        Text = typed;
        idAtEntry = now;   // ответили — следующий уход из поля тот же id уже не спрашивает
        if (before.Length == 0 || now.Length == 0 || string.Equals(before, now, StringComparison.Ordinal)) return;
        ask(owner, kind, before, now);
    }

    public string? Text
    {
        get => property.GetValue(owner)?.ToString();
        set
        {
            var nullable = new NullabilityInfoContext().Create(property).WriteState == NullabilityState.Nullable;
            // Без OnPropertyChanged: иначе привязка перечитает значение посреди набора текста.
            object? stored;
            if (property.PropertyType == typeof(int))
            {
                // числа (пороги качества): нечисло просто не применяется
                if (!int.TryParse(value?.Trim(), out var number)) return;
                stored = number;
            }
            else stored = string.IsNullOrWhiteSpace(value) ? (nullable ? null : "") : value;
            if (Equals(stored, property.GetValue(owner))) return;
            property.SetValue(owner, stored);
            ctx.Changed();
        }
    }
}

public sealed class BoolNode(object owner, PropertyInfo property, EditorContext ctx)
    : ConfigNode(NodeFactory.DisplayName(property), NodeFactory.DescriptionOf(property))
{
    public bool Value
    {
        get => property.GetValue(owner) is true;
        set
        {
            if (Value == value) return;
            property.SetValue(owner, value);
            OnPropertyChanged();
            ctx.Changed();
        }
    }
}

/// <summary>Список строк (маски, пакеты, хосты): по одной на строку. Для масок путей — предпросмотр совпадений.</summary>
public sealed partial class StringListNode : ConfigNode
{
    private readonly List<string> list;
    private readonly EditorContext ctx;
    private readonly Action<List<string>>? sync;

    /// <param name="sync">Для словарей, показанных строками «ключ = значение»: перенести строки обратно в словарь.</param>
    public StringListNode(List<string> list, string name, string? description, MaskBase maskBase, EditorContext ctx, Action<List<string>>? sync = null)
        : base(name, description)
    {
        this.list = list;
        this.ctx = ctx;
        this.sync = sync;
        MaskBase = maskBase;
    }

    public MaskBase MaskBase { get; }
    public bool CanPreview => MaskBase != MaskBase.None;

    [ObservableProperty]
    private string? previewText;

    [ObservableProperty]
    private bool isPreviewing;

    public string Text
    {
        get => string.Join(Environment.NewLine, list);
        set
        {
            var items = (value ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            if (items.SequenceEqual(list)) return;
            list.Clear();
            list.AddRange(items);
            sync?.Invoke(list);
            ctx.Changed(); // без OnPropertyChanged — не сбивать каретку при наборе
            PreviewText = null;
        }
    }

    [RelayCommand]
    private async Task PreviewAsync()
    {
        IsPreviewing = true;
        try
        {
            var masks = list.ToList();
            var configDir = ctx.ConfigDir;
            var root = ctx.Root;
            PreviewText = await Task.Run(() => MaskPreview.Run(MaskBase, masks, configDir, root));
        }
        catch (Exception ex)
        {
            PreviewText = "Ошибка: " + ex.Message;
        }
        finally
        {
            IsPreviewing = false;
        }
    }
}

/// <summary>Способ поиска в списке формы: id и подпись («Секция конфига»).</summary>
public sealed record FindKindOption(string Id, string Title, string Hint)
{
    public override string ToString() => Title;
}

/// <summary>
/// «Найти по» в карточке записи реестра (0.7.16): строки «способ — значение — сработал ли» вместо списка со своей карточкой.
/// У секции — путь и маска значения рядом, у кода и пакета — «в глубине». Пишет прямо в find записи.
/// </summary>
public sealed partial class FindListNode : ConfigNode
{
    private readonly List<Tools.C4Gen.Config.ResourceFind> list;
    private readonly EditorContext ctx;

    public FindListNode(List<Tools.C4Gen.Config.ResourceFind> list, string name, string? description, EditorContext ctx) : base(name, description)
    {
        this.list = list;
        this.ctx = ctx;
        foreach (var find in list) Rows.Add(new FindRowNode(find, this));
    }

    public static IReadOnlyList<FindKindOption> Kinds { get; } =
        Tools.C4Gen.Config.ResourceFind.Kinds.Select(k => new FindKindOption(k.Id, k.Title, k.Hint)).ToList();

    public ObservableCollection<FindRowNode> Rows { get; } = [];

    public bool IsEmpty => Rows.Count == 0;

    internal void Changed() => ctx.Changed();

    /// <summary>Подсказки пути секции — ключи конфигов последней генерации (0.7.30).</summary>
    internal IReadOnlyList<Tools.C4Gen.Engine.ConfigKeyEntry> Suggest(string? typed) => ctx.SuggestKeys?.Invoke(typed) ?? [];

    /// <summary>Есть ли у кого «Проверить способы»: есть что проверять и есть чем.</summary>
    public bool CanProbe => ctx.ProbeFinds is not null && Rows.Count > 0;

    /// <summary>Идёт проход по файлам.</summary>
    [ObservableProperty]
    private bool isProbing;

    /// <summary>
    /// «Проверить способы» (0.7.30): проход по конфигам и тексту файлов без генерации для способов этой записи. Ответ — под каждым
    /// способом: где совпало; правка способа сбрасывает его ответ (он уже о другом).
    /// </summary>
    [RelayCommand]
    private async Task ProbeAsync()
    {
        if (ctx.ProbeFinds is not { } probe || IsProbing) return;
        IsProbing = true;
        try
        {
            var rows = Rows.ToList();
            var results = await probe(rows.Select(r => r.Find).ToList());
            foreach (var row in rows) row.SetProbe(results.FirstOrDefault(r => r.Index == rows.IndexOf(row)));
        }
        catch (Exception ex)
        {
            // граница команды: проход не должен ронять окно; причина — под способами
            foreach (var row in Rows) row.SetProbe(null, ex.Message);
        }
        finally
        {
            IsProbing = false;
        }
    }

    /// <summary>Сработал ли способ по последней генерации (номер строки = номер в find).</summary>
    internal Tools.C4Gen.Engine.FindHit? HitOf(FindRowNode row) => ctx.FindHit?.Invoke(Rows.IndexOf(row));

    /// <summary>«＋ способ поиска»: у записи без способов — проект, дальше — секция (адрес, под которым вызывают сервис).</summary>
    [RelayCommand]
    private void Add()
    {
        var find = new Tools.C4Gen.Config.ResourceFind
        {
            By = list.Count == 0 ? Tools.C4Gen.Config.ResourceFind.Project : Tools.C4Gen.Config.ResourceFind.Section,
        };
        if (find.By == Tools.C4Gen.Config.ResourceFind.Section) find.Path = "**";
        list.Add(find);
        Rows.Add(new FindRowNode(find, this));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanProbe));
        ctx.Changed();
    }

    internal void Remove(FindRowNode row)
    {
        list.Remove(row.Find);
        Rows.Remove(row);
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanProbe));
        ctx.Changed();
    }
}

/// <summary>Подсказка пути секции (0.7.30): путь из конфигов последней генерации, сколько проектов его содержат, «подставить».</summary>
public sealed class KeySuggestion
{
    public KeySuggestion(Tools.C4Gen.Engine.ConfigKeyEntry entry, Action<string> pick)
    {
        Path = entry.Path;
        CountText = entry.CountText;
        Projects = string.Join(", ", entry.Projects.Take(6));
        PickCommand = new RelayCommand(() => pick(entry.Path));
    }

    public string Path { get; }

    public string CountText { get; }

    /// <summary>Какие проекты — подсказка к строке.</summary>
    public string Projects { get; }

    public IRelayCommand PickCommand { get; }
}

/// <summary>Строка «Найти по»: способ, значение (у секции — путь и маска), «в глубине», точка «сработал ли», удалить.</summary>
public sealed partial class FindRowNode : ObservableObject
{
    private readonly FindListNode owner;

    public FindRowNode(Tools.C4Gen.Config.ResourceFind find, FindListNode owner)
    {
        Find = find;
        this.owner = owner;
    }

    public Tools.C4Gen.Config.ResourceFind Find { get; }

    /// <summary>Пустое обязательное значение способа (0.7.7): текст под строкой.</summary>
    public string? ProblemText { get; private set; }

    public bool HasProblem => ProblemText is not null;

    internal void SetProblems(IReadOnlyList<ConfigProblem> problems)
    {
        var text = problems.Count == 0 ? null : string.Join(" ", problems.Select(p => p.Text));
        if (text == ProblemText) return;
        ProblemText = text;
        OnPropertyChanged(nameof(ProblemText));
        OnPropertyChanged(nameof(HasProblem));
    }

    /// <summary>
    /// Способ. Поля, которых у нового способа не бывает, сбрасываются — иначе загрузка конфига остановится
    /// («path не у секции», «deep не у кода и пакета»); у секции без пути — «**».
    /// </summary>
    public string By
    {
        get => Find.By;
        set
        {
            value = (value ?? "").Trim();
            if (value.Length == 0 || value == Find.By) return;
            Find.By = value;
            if (value == Tools.C4Gen.Config.ResourceFind.Section) Find.Path ??= "**";
            else Find.Path = null;
            if (value is not (Tools.C4Gen.Config.ResourceFind.Code or Tools.C4Gen.Config.ResourceFind.Package)) Find.Deep = false;
            // значение прежнего способа к новому не подходит: фрагмент кода стал бы маской значения секции (макет 18)
            Find.Value = "";
            ClearProbe();
            OnPropertyChanged(string.Empty);
            owner.Changed();
        }
    }

    public bool IsSection => Find.By == Tools.C4Gen.Config.ResourceFind.Section;
    public bool CanDeep => Find.By is Tools.C4Gen.Config.ResourceFind.Code or Tools.C4Gen.Config.ResourceFind.Package;

    /// <summary>Подсказка к значению по способу: что вписывать.</summary>
    public string? Hint => FindListNode.Kinds.FirstOrDefault(k => k.Id == Find.By)?.Hint;

    public string Value
    {
        get => Find.Value;
        set
        {
            value ??= "";
            if (value == Find.Value) return;
            Find.Value = value;
            ClearProbe();
            OnPropertyChanged(nameof(SecretWarning));
            OnPropertyChanged(nameof(HasSecretWarning));
            owner.Changed();   // без OnPropertyChanged(Value) — не сбивать каретку
        }
    }

    /// <summary>Путь секции (path); у других способов не бывает.</summary>
    public string? SectionPath
    {
        get => Find.Path;
        set
        {
            value = string.IsNullOrWhiteSpace(value) ? null : value;
            if (value == Find.Path) return;
            Find.Path = value;
            ClearProbe();
            OnPropertyChanged(nameof(Suggestions));
            OnPropertyChanged(nameof(HasSuggestions));
            OnPropertyChanged(nameof(SecretWarning));
            OnPropertyChanged(nameof(HasSecretWarning));
            owner.Changed();
        }
    }

    /// <summary>Подсказки пути (0.7.30): ключи конфигов последней генерации по набранному — пути без значений.</summary>
    public IReadOnlyList<KeySuggestion> Suggestions
    {
        get
        {
            if (!IsSection) return Array.Empty<KeySuggestion>();
            return owner.Suggest(Find.Path).Select(k => new KeySuggestion(k, Pick)).ToList();
        }
    }

    public bool HasSuggestions => Suggestions.Count > 0;

    /// <summary>Выбрана подсказка: путь встаёт в поле.</summary>
    private void Pick(string path)
    {
        Find.Path = path;
        ClearProbe();
        OnPropertyChanged(nameof(SectionPath));
        OnPropertyChanged(nameof(Suggestions));
        OnPropertyChanged(nameof(HasSuggestions));
        OnPropertyChanged(nameof(SecretWarning));
        OnPropertyChanged(nameof(HasSecretWarning));
        owner.Changed();
    }

    /// <summary>Путь похож на секрет и задано значение: оно попадёт в кэш фактов (0.7.30, макет 18).</summary>
    public string? SecretWarning => Tools.C4Gen.Config.SecretPaths.WarningFor(Find);

    public bool HasSecretWarning => SecretWarning is not null;

    /// <summary>Ответ «Проверить способы» по этому способу (0.7.30); пусто — не проверяли или способ правили после.</summary>
    public string? ProbeText { get; private set; }

    public bool HasProbe => ProbeText is not null;

    /// <summary>Ключ для цвета: hit, miss, unknown.</summary>
    public string ProbeKey { get; private set; } = "";

    internal void SetProbe(Tools.C4Gen.Engine.FindProbeResult? result, string? error = null)
    {
        if (result is null && error is null) return;
        ProbeKey = result?.State switch
        {
            Tools.C4Gen.Engine.FindHitState.Hit => "hit",
            Tools.C4Gen.Engine.FindHitState.Miss => "miss",
            _ => "unknown",
        };
        var mark = ProbeKey switch { "hit" => "✓ ", "miss" => "✕ ", _ => "? " };
        ProbeText = result is null ? $"? проверить не удалось: {error}" : mark + result.Text;
        OnPropertyChanged(nameof(ProbeText));
        OnPropertyChanged(nameof(HasProbe));
        OnPropertyChanged(nameof(ProbeKey));
    }

    private void ClearProbe()
    {
        OnPropertyChanged(nameof(HitKey));
        OnPropertyChanged(nameof(HitTip));
        if (ProbeText is null) return;
        ProbeText = null;
        ProbeKey = "";
        OnPropertyChanged(nameof(ProbeText));
        OnPropertyChanged(nameof(HasProbe));
        OnPropertyChanged(nameof(ProbeKey));
    }

    public bool Deep
    {
        get => Find.Deep;
        set
        {
            if (value == Find.Deep) return;
            Find.Deep = value;
            ClearProbe();
            OnPropertyChanged();
            owner.Changed();
        }
    }

    /// <summary>Точка: hit — сработал, miss — не сработал, unknown — неизвестно; пусто — генерации не было.</summary>
    public string HitKey => owner.HitOf(this)?.State switch
    {
        Tools.C4Gen.Engine.FindHitState.Hit => "hit",
        Tools.C4Gen.Engine.FindHitState.Miss => "miss",
        Tools.C4Gen.Engine.FindHitState.Unknown => "unknown",
        _ => "",
    };

    public string? HitTip => owner.HitOf(this)?.Text is { Length: > 0 } text ? text : null;

    [RelayCommand]
    private void Remove() => owner.Remove(this);
}

/// <summary>Вложенный объект (sources.frontend, resources[].match, advanced.events).</summary>
public sealed class ObjectNode : ConfigNode
{
    public ObjectNode(string name, string? description, IReadOnlyList<ConfigNode> children, IEnumerable<HiddenField>? hidden = null)
        : base(name, description)
    {
        Children = children;
        HiddenFields = new ObservableCollection<HiddenField>(hidden ?? Array.Empty<HiddenField>());
        foreach (var field in HiddenFields)
            field.Cleared += cleared =>
            {
                HiddenFields.Remove(cleared);
                OnPropertyChanged(nameof(HasHidden));
            };
    }

    public IReadOnlyList<ConfigNode> Children { get; }

    /// <summary>«Скрытые поля со значениями»: поля не своего типа записи, в которых лежит значение (0.7.16, хвост 0.7.7).</summary>
    public ObservableCollection<HiddenField> HiddenFields { get; }

    public bool HasHidden => HiddenFields.Count > 0;

    private IReadOnlyList<CardRow> rows = Array.Empty<CardRow>();
    public IReadOnlyList<CardRow> Rows => rows;
    public IReadOnlyList<CardRow> MoreRows { get; private set; } = Array.Empty<CardRow>();
    public bool HasMore => MoreRows.Count > 0;

    private bool moreExpanded;
    public bool MoreExpanded
    {
        get => moreExpanded;
        set => SetProperty(ref moreExpanded, value);
    }

    internal void ArrangeCard(bool missingType)
    {
        var fields = Children.ToDictionary(n => n.Name);
        var (main, more) = CardLayout.Group(fields.Keys, missingType);
        rows = CardRow.Pair(main.Select(k => fields[k]).ToArray());
        MoreRows = more.Select(k => new CardRow(fields[k], null)).ToList();
    }

    internal void ArrangeDetails(string first)
    {
        var ordered = Children.OrderBy(n => n.Name == first ? 0 : n.Name == "title" ? 1 : 2);
        rows = CardRow.Pair(ordered.ToArray());
    }

    internal void ArrangeSource()
    {
        var fields = Children.ToDictionary(n => n.Name);
        var layout = new List<CardRow>();
        foreach (var group in new[] { new[] { "analyzer", "kind" }, new[] { "path" }, new[] { "system", "id" } })
        {
            var nodes = group.Where(fields.ContainsKey).Select(key => fields[key]).ToArray();
            layout.AddRange(CardRow.Pair(nodes));
            foreach (var key in group) fields.Remove(key);
        }
        // Исключения и новые поля схемы остаются доступны. Enabled уже есть в списке.
        layout.AddRange(fields.Values.Where(n => n.Name != "enabled").Select(n => new CardRow(n, null)));
        rows = layout;
    }

    internal void RevealErrors()
    {
        if (!HasMore) return;
        // LinkMarks ставит ошибку calls[i].to на поле вложенной связи и на запись верхнего уровня.
        MoreExpanded = CardLayout.Expand(MoreExpanded, MoreRows.Select(r => r.Left), n => n.HasError,
            n => n is ObjectListNode links
                ? links.Items.SelectMany(i => i.Node.Children)
                : Enumerable.Empty<ConfigNode>());
    }
}

/// <summary>Строка карточки: одно поле во всю ширину или два коротких рядом.</summary>
public sealed record CardRow(ConfigNode Left, ConfigNode? Right)
{
    public int LeftSpan => Right is null ? 3 : 1;

    /// <summary>Длинные поля по умолчанию занимают всю строку.</summary>
    private static readonly HashSet<string> Wide = new(StringComparer.OrdinalIgnoreCase) { "title", "description" };

    public static bool IsShort(ConfigNode node) => node is BoolNode || node is ScalarNode && !Wide.Contains(node.Name);

    public static IReadOnlyList<CardRow> Pair(IReadOnlyList<ConfigNode> nodes)
    {
        var rows = new List<CardRow>();
        for (var i = 0; i < nodes.Count; i++)
        {
            if (IsShort(nodes[i]) && i + 1 < nodes.Count &&
                (IsShort(nodes[i + 1]) || CardLayout.ShareTitle(nodes[i].Name, nodes[i + 1].Name)))
            {
                rows.Add(new CardRow(nodes[i], nodes[i + 1]));
                i++;
            }
            else rows.Add(new CardRow(nodes[i], null));
        }
        return rows;
    }
}

/// <summary>Статус строки таблицы по последней генерации: точка, текст для поиска, подсказка.</summary>
public sealed record RowStatus(Tools.C4Gen.Engine.RegistryRowState State, string Text, string Tip,
    IReadOnlyList<Tools.C4Gen.Engine.RegistryFindHit>? Hits, string? Element)
{
    /// <summary>Ключ точки для стиля: ok, miss, off, new; пусто — точки нет.</summary>
    public string Key => State switch
    {
        Tools.C4Gen.Engine.RegistryRowState.Found => "ok",
        Tools.C4Gen.Engine.RegistryRowState.Missing => "miss",
        Tools.C4Gen.Engine.RegistryRowState.Disabled => "off",
        Tools.C4Gen.Engine.RegistryRowState.New => "new",
        _ => "",
    };
}

public sealed class ListItemNode : ObservableObject
{
    public ListItemNode(object item) => Item = item;

    /// <summary>
    /// Строка «Авто» таблицы «Элементы» (UI-01): элемент найден по соглашениям анализатора. Запись не из c4gen.json —
    /// её нельзя изменить, удалить или сохранить; карточка только для просмотра.
    /// </summary>
    public static ListItemNode ForAuto(AutoElement auto) =>
        new(new Tools.C4Gen.Config.ElementEntry { Type = auto.Type, Id = auto.Id, Title = auto.Title, System = auto.SystemId })
        {
            Auto = auto,
            Node = new ObjectNode("", null, Array.Empty<ConfigNode>()),
        };

    public object Item { get; }

    /// <summary>Найден по соглашениям (строка «Авто»); null — явная запись конфига.</summary>
    public AutoElement? Auto { get; private init; }
    public bool IsAuto => Auto is not null;
    /// <summary>Флажок «вкл» есть только у явной записи.</summary>
    public bool CanToggle => Auto is null;

    private ObjectNode node = null!;
    public ObjectNode Node
    {
        get => node;
        set => SetProperty(ref node, value);
    }

    /// <summary>Отметить изменение конфига и перестроить карточку (после правки из строки таблицы).</summary>
    internal Action? Changed { get; set; }
    internal Func<ObjectNode>? Rebuild { get; set; }

    /// <summary>
    /// Ячейка таблицы по имени свойства элемента: строка как есть, флаг — «да», список — через «; »
    /// (у объектов списка — их Title: «Адрес: redis:6379»).
    /// </summary>
    [System.Runtime.CompilerServices.IndexerName("Cell")]
    public string this[string name] => Format(Item.GetType().GetProperty(name)?.GetValue(Item));

    private static string Format(object? value) => value switch
    {
        null => "",
        string text => text,
        bool flag => flag ? "да" : "",
        IEnumerable items => string.Join("; ", items.Cast<object?>().Select(Short)),
        _ => value.ToString() ?? "",
    };

    /// <summary>Элемент списка в ячейке: свой ToString (ссылка «portal — работает через»), иначе Title («Адрес: redis:6379»).</summary>
    private static string Short(object? x)
    {
        if (x is null) return "";
        if (x is string text) return text;
        var type = x.GetType();
        if (type.GetMethod("ToString", Type.EmptyTypes)?.DeclaringType != typeof(object)) return x.ToString() ?? "";
        return type.GetProperty("Title")?.GetValue(x) as string ?? x.ToString() ?? "";
    }

    /// <summary>Тип записи (свойство Type: service, resource…) — для фильтра таблицы и полей карточки.</summary>
    public string? ItemType => Item.GetType().GetProperty("Type")?.GetValue(Item) as string;

    /// <summary>По чему перестраивается карточка: тип записи реестра или способ поиска (у section — путь, у code — «в глубине»).</summary>
    internal string? Discriminator => ItemType ?? (Item as Tools.C4Gen.Config.ResourceFind)?.By;

    /// <summary>Для какого типа построена карточка: сменили тип — карточку перестроить.</summary>
    internal string? BuiltFor { get; set; }

    /// <summary>Статус по последней генерации (таблица реестра): найден, не найден, выключен, новая; null — не генерировалась.</summary>
    internal Func<RowStatus?>? StatusSource { get; set; }
    internal Func<string?, GatewayDetails?>? GatewaySource { get; set; }
    public GatewayDetails? Gateway => GatewaySource?.Invoke(RowStatus?.Element);
    public SourceDetails? SourceResult { get; internal set; }
    public string SourceTitle => Item switch
    {
        Tools.C4Gen.Config.SourceConfig source when !string.IsNullOrWhiteSpace(source.Path) => source.Path,
        Tools.C4Gen.Config.SourceConfig source when !string.IsNullOrWhiteSpace(source.Id) => source.Id,
        _ => "Новый источник",
    };
    public string SourceSubtitle => Item is Tools.C4Gen.Config.SourceConfig source
        ? string.Join(" · ", new[] { source.Analyzer, source.Kind, source.System }.Where(s => !string.IsNullOrWhiteSpace(s)))
        : "";
    public RowStatus? RowStatus => StatusSource?.Invoke();
    /// <summary>Текст статуса — для поиска по таблице («не найден»).</summary>
    public string Status => RowStatus?.Text ?? "";
    /// <summary>Точка-статус в строке: ok, miss, off, new; пусто — точки нет.</summary>
    public string StatusKey => RowStatus?.Key ?? "";
    public string? StatusTip => RowStatus is { Tip.Length: > 0 } s ? s.Tip : null;

    /// <summary>Сработал ли способ поиска записи реестра (номер в find): по статусу записи (<see cref="Tools.C4Gen.Engine.RegistryRows.HitOf"/>).</summary>
    internal Tools.C4Gen.Engine.FindHit? FindHitAt(int index) =>
        Item is Tools.C4Gen.Config.ElementEntry entry && RowStatus is { } row
            ? Tools.C4Gen.Engine.RegistryRows.HitOf(entry, index, row.State, row.Hits)
            : null;

    /// <summary>Тип в колонке таблицы: у записи реестра шлюз — «gateway» (подтип service), иначе свойство Type.</summary>
    public string TypeText => Item is Tools.C4Gen.Config.ElementEntry entry ? Tools.C4Gen.Engine.RegistryRows.DisplayType(entry) ?? "" : ItemType ?? "";

    /// <summary>«Найти по» одной строкой («проект Acme.Payments.Api · секция ** = *payments-api*»); у других записей — пусто.</summary>
    public string FindText => Auto?.FindText ?? (Item is Tools.C4Gen.Config.ElementEntry entry ? CardLayout.FindText(entry) : "");

    /// <summary>«связей · N» под «Найти по» (v74); у строки «Авто», библиотеки и записи без связей — пусто.</summary>
    public string LinksText => Auto is null && Item is Tools.C4Gen.Config.ElementEntry entry ? CardLayout.LinksText(entry) : "";
    public bool HasLinks => LinksText.Length > 0;

    /// <summary>Пояснение в карточке библиотеки: связей у неё нет, их строит анализ (v74).</summary>
    public bool IsLibrary => Auto is null && Item is Tools.C4Gen.Config.ElementEntry { Type: Tools.C4Gen.Config.ElementEntry.Library };

    /// <summary>Включён ли элемент (свойство Enabled), — флажок в строке таблицы; у элементов без Enabled всегда true.</summary>
    public bool IsEnabledItem
    {
        get => Item.GetType().GetProperty("Enabled")?.GetValue(Item) is not false;
        set
        {
            var property = Item.GetType().GetProperty("Enabled");
            if (IsAuto || property is null || property.PropertyType != typeof(bool) || IsEnabledItem == value) return;
            property.SetValue(Item, value);
            if (Rebuild is not null) Node = Rebuild();   // карточка показывает то же значение
            Changed?.Invoke();
            OnPropertyChanged(string.Empty);
        }
    }

    /// <summary>Текст для поиска по таблице: все ячейки строки.</summary>
    public string SearchText => string.Join(" ", Item.GetType().GetProperties()
        .Where(p => p.GetIndexParameters().Length == 0 && p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
        .Select(p => Format(p.GetValue(Item)))
        .Concat(Auto is null ? Array.Empty<string>() : new[] { "авто", Auto.FindText, Auto.Fqn }));

    public string CardHeader => Item switch
    {
        Tools.C4Gen.Config.SystemConfig system when string.IsNullOrWhiteSpace(system.Id) => "Новая запись",
        Tools.C4Gen.Config.ActorConfig actor when string.IsNullOrWhiteSpace(actor.Id) => "Новая запись",
        Tools.C4Gen.Config.ElementEntry entry when string.IsNullOrWhiteSpace(entry.Id)
            && !entry.ProjectKeys.Any() && string.IsNullOrWhiteSpace(entry.Title) => "Новая запись",
        Tools.C4Gen.Config.ElementEntry element => element.Label,
        _ => Header,
    };

    private static readonly string[] HeaderProperties = ["Id", "Name", "Section", "To", "Title", "Path", "Kind"];

    /// <summary>
    /// Заголовок в списке: id, name, section, title или kind элемента; если их нет — первое заполненное строковое
    /// поле, затем первая маска из списка (layers без имени покажут «*.Domain»).
    /// </summary>
    public string Header
    {
        get
        {
            var type = Item.GetType();
            foreach (var name in HeaderProperties)
                if (type.GetProperty(name)?.GetValue(Item) is string { Length: > 0 } value) return value;
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).ToList();
            foreach (var p in properties.Where(p => p.PropertyType == typeof(string)))
                if (p.GetValue(Item) is string { Length: > 0 } value) return value;
            foreach (var p in properties.Where(p => p.PropertyType == typeof(List<string>)))
                if (p.GetValue(Item) is List<string> { Count: > 0 } values) return values[0] + (values.Count > 1 ? $" (+{values.Count - 1})" : "");
            return "(новый)";
        }
    }

    /// <summary>Заголовок и ячейки таблицы перечитываются (правка в карточке).</summary>
    public void RefreshHeader() => OnPropertyChanged(string.Empty);

    internal Func<LinkKind, string, IReadOnlyList<ConfigReference>>? ReferencesProvider { get; set; }
    internal Action<ConfigReference>? ReferenceOpener { get; set; }

    /// <summary>
    /// «На запись ссылаются» (0.7.18, решение 17.12): места c4gen.json со ссылками на id этой записи реестра — актор, внешняя система,
    /// библиотека, с переходом к записи. Считается при каждом чтении: правка в карточке и переименование перечитывают строку.
    /// У записи без id и у не-записей реестра (акторы) — пусто.
    /// </summary>
    public IReadOnlyList<ReferenceRow> References
    {
        get
        {
            if (ReferencesProvider is not { } provider || Item is not Tools.C4Gen.Config.ElementEntry { Id: { Length: > 0 } id }) return [];
            return provider(LinkKind.Element, id).Select(r => new ReferenceRow(r, ReferenceOpener)).ToList();
        }
    }

    /// <summary>Есть ли ссылки на запись: без них блока в карточке нет.</summary>
    public bool HasReferences => References.Count > 0;

    private bool hasChanges;

    /// <summary>Запись изменена и не сохранена (0.7.17) — точка в строке.</summary>
    public bool HasChanges
    {
        get => hasChanges;
        set => SetProperty(ref hasChanges, value);
    }

    private int errors;
    private int warnings;

    /// <summary>В записи (любое поле, ссылки внутри) есть ошибка проверки ссылок (0.7.7) — «!» в строке.</summary>
    public bool HasError => errors > 0;

    /// <summary>Только предупреждения.</summary>
    public bool HasWarningOnly => errors == 0 && warnings > 0;

    public string? ProblemTip => errors + warnings == 0 ? null
        : (errors > 0 ? $"Ошибок ссылок: {errors}" : "") + (errors > 0 && warnings > 0 ? ", " : "") + (warnings > 0 ? $"предупреждений: {warnings}" : "");

    public void SetProblems(IReadOnlyList<ConfigProblem> problems)
    {
        var e = problems.Count(p => p.Level == ConfigLevel.Error);
        var w = problems.Count - e;
        if (e == errors && w == warnings) return;
        errors = e;
        warnings = w;
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasWarningOnly));
        OnPropertyChanged(nameof(ProblemTip));
    }
}

/// <summary>Список объектов: systems, sources, resources[].find.</summary>
public partial class ObjectListNode : ConfigNode
{
    private readonly IList list;
    private readonly Type itemType;
    private readonly EditorContext ctx;

    private readonly Func<IReadOnlyList<ListPreset>>? presets;
    private IReadOnlyList<ListPreset>? loadedPresets;

    public ObjectListNode(IList list, Type itemType, string name, string? description, EditorContext ctx,
        Func<IReadOnlyList<ListPreset>>? presets = null) : base(name, description)
    {
        this.list = list;
        this.itemType = itemType;
        this.ctx = ctx;
        this.presets = presets;
        foreach (var item in list) Items.Add(Wrap(item!));
        SelectedItem = Items.FirstOrDefault();
    }

    public bool HasPresets => presets is not null;

    /// <summary>Подсказка под заголовком списка: у calls записи реестра — как работает связь (v74); у остальных — нет.</summary>
    public string? InlineHint => Name == "calls" && itemType == typeof(Tools.C4Gen.Config.ElementLink) ? CardLayout.CallsHint : null;
    public bool HasInlineHint => InlineHint is not null;

    /// <summary>Тип элементов списка (ElementEntry, ActorConfig…).</summary>
    public Type ItemType => itemType;

    /// <summary>Заготовки: считаются при первом обращении (поиск по папке профиля не задерживает открытие формы).</summary>
    public IReadOnlyList<ListPreset> Presets => loadedPresets ??= presets?.Invoke() ?? Array.Empty<ListPreset>();

    /// <summary>Выбор заготовки добавляет элемент; поле сразу сбрасывается.</summary>
    [ObservableProperty]
    private ListPreset? pickedPreset;

    partial void OnPickedPresetChanged(ListPreset? value)
    {
        if (value is null) return;
        var item = value.Create();
        list.Add(item);
        var wrapper = Wrap(item);
        Items.Add(wrapper);
        SelectedItem = wrapper;
        ctx.Changed();
        // источник взят — список кандидатов пересчитается при следующем открытии
        loadedPresets = null;
        OnPropertyChanged(nameof(Presets));
        PickedPreset = null;
    }

    public ObservableCollection<ListItemNode> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private ListItemNode? selectedItem;

    public bool HasSelection => SelectedItem is not null;

    private ListItemNode Wrap(object item)
    {
        var wrapper = new ListItemNode(item);
        var itemCtx = new EditorContext(() =>
        {
            wrapper.RefreshHeader();
            ctx.Changed();
            ItemChanged(wrapper);
            RebuildIfTypeChanged(wrapper);
        }, () => ctx.ConfigDir, () => ctx.Root)
        {
            ElementIds = ctx.ElementIds, FindHit = i => wrapper.FindHitAt(i), CreateRecord = ctx.CreateRecord, OpenCatalogs = ctx.OpenCatalogs,
            IdChanged = ctx.IdChanged, References = ctx.References, OpenReference = ctx.OpenReference,
            SuggestKeys = ctx.SuggestKeys, ProbeFinds = ctx.ProbeFinds,
        };
        wrapper.ReferencesProvider = ctx.References;
        wrapper.ReferenceOpener = ctx.OpenReference;
        wrapper.Rebuild = () =>
        {
            wrapper.BuiltFor = wrapper.Discriminator;
            return NodeFactory.BuildObject(item, "", null, itemCtx);
        };
        wrapper.Changed = () =>
        {
            ctx.Changed();
            ItemChanged(wrapper);
        };
        wrapper.Node = wrapper.Rebuild();
        Attached(wrapper);
        return wrapper;
    }

    /// <summary>
    /// Сменили тип записи (service → resource) — карточка показывает поля нового типа. Перестраивается после обработки
    /// текущего ввода: поле типа, из которого пришла правка, ещё на экране. Значения скрытых полей остаются в записи.
    /// </summary>
    private static void RebuildIfTypeChanged(ListItemNode wrapper)
    {
        if (string.Equals(wrapper.Discriminator, wrapper.BuiltFor, StringComparison.OrdinalIgnoreCase) || wrapper.Rebuild is null) return;
        wrapper.BuiltFor = wrapper.Discriminator;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) wrapper.Node = wrapper.Rebuild();
        else dispatcher.InvokeAsync(() => { wrapper.Node = wrapper.Rebuild!(); }, System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>Элемент поменялся (поле в карточке или флажок в строке).</summary>
    protected virtual void ItemChanged(ListItemNode item) { }

    /// <summary>Новая пустая запись перед добавлением (таблица ставит тип из фильтра).</summary>
    protected virtual object? CreateItem(string? choice) => Activator.CreateInstance(itemType);

    /// <summary>Обёртка добавлена в список (таблица подключает статус).</summary>
    protected virtual void Attached(ListItemNode item) { }

    [RelayCommand]
    private void Add(string? choice)
    {
        var item = CreateItem(choice);
        if (item is null) return;
        list.Add(item);
        var wrapper = Wrap(item);
        Items.Add(wrapper);
        SelectedItem = wrapper;
        ctx.Changed();
    }

    [RelayCommand]
    private void RemoveLink(ListItemNode? row)
    {
        if (row is null || !Items.Contains(row)) return;
        SelectedItem = row;
        Remove();
    }

    [RelayCommand]
    private void Remove()
    {
        // строка «Авто» и прочие строки не из списка конфига не удаляются
        if (SelectedItem is null || !Items.Contains(SelectedItem)) return;
        var index = Items.IndexOf(SelectedItem);
        list.Remove(SelectedItem.Item);
        Items.Remove(SelectedItem);
        SelectedItem = AfterRemove(index);
        ctx.Changed();
    }

    /// <summary>Что выбрать после удаления: соседнюю запись; таблица закрывает карточку.</summary>
    protected virtual ListItemNode? AfterRemove(int index) => Items.Count == 0 ? null : Items[Math.Min(index, Items.Count - 1)];

    /// <summary>
    /// Выделить элемент по ключу (переход из действий «исправить в конфиге» и из «Что изменится»): ключ разницы
    /// (<see cref="Tools.C4Gen.Config.ConfigDiff.KeyOf(object, int)"/> — id, «analyzer:path», «#номер»), заголовок, затем
    /// запись реестра без id — по способу поиска «проект» (имя проекта, папка фронта).
    /// </summary>
    public void Select(string id) => SelectedItem = Items.Where((item, i) => string.Equals(Tools.C4Gen.Config.ConfigDiff.KeyOf(item.Item, i), id, StringComparison.OrdinalIgnoreCase)).FirstOrDefault()
        ?? Items.FirstOrDefault(i => string.Equals(i.Header, id, StringComparison.OrdinalIgnoreCase))
        ?? Items.FirstOrDefault(i => i.SearchText.Contains(id, StringComparison.OrdinalIgnoreCase))
        ?? SelectedItem;
}

/// <summary>
/// Список объектов таблицей (0.7.16): колонки (<see cref="Columns"/>, ячейки — <see cref="ListItemNode"/>[свойство]), поиск,
/// фильтр по типу записи, флажок «вкл» и статус-точка в строке, карточка справа от таблицы — открыта, пока выбрана
/// запись (выбор строки открывает, Esc и ✕ — закрывают). Для реестра «Элементы» и акторов.
/// </summary>
public sealed partial class ObjectTableNode : ObjectListNode
{
    public const string AllTypes = "все типы";

    private readonly TableTypes? types;
    private Func<object, int, RowStatus?>? status;
    private Func<string?>? statusCaption;

    public ObjectTableNode(IList list, Type itemType, string name, string? description, EditorContext ctx,
        IReadOnlyList<TableColumn> columns, TableTypes? types = null,
        Func<IReadOnlyList<ListPreset>>? presets = null) : base(list, itemType, name, description, ctx, presets)
    {
        Columns = columns;
        this.types = types;
        TypeFilters = types is { Filters.Count: > 0 } ? new[] { AllTypes }.Concat(types.Filters).ToArray() : Array.Empty<string>();
        foreach (var item in Items) Rows.Add(item);
        View = System.Windows.Data.CollectionViewSource.GetDefaultView(Rows);
        View.Filter = o => o is ListItemNode item && Matches(item);
        Items.CollectionChanged += (_, args) =>
        {
            MirrorItems(args);
            ShowAuto();
            OnPropertyChanged(nameof(Summary));
            OnPropertyChanged(nameof(EmptyText));
        };
        // Системы, как и до перехода на таблицу, открываются на первой записи.
        if (!IsSystems) SelectedItem = null;
    }

    public IReadOnlyList<TableColumn> Columns { get; }

    /// <summary>Строки таблицы: записи конфига (<see cref="ObjectListNode.Items"/>), за ними — строки «Авто» (UI-01).</summary>
    public ObservableCollection<ListItemNode> Rows { get; } = [];

    public ICollectionView View { get; }

    // ------------------------------------------------------------ строки «Авто»

    private IReadOnlyList<AutoElement> autoAll = Array.Empty<AutoElement>();
    private readonly List<ListItemNode> autoRows = [];

    /// <summary>Сколько строк «Авто» в таблице.</summary>
    public int AutoCount => autoRows.Count;

    /// <summary>Элементы по соглашениям из последней генерации: строки «Авто» после записей конфига; пусто — строк нет.</summary>
    public void SetAuto(IReadOnlyList<AutoElement> elements)
    {
        autoAll = elements;
        ShowAuto();
    }

    /// <summary>Записи конфига идут первыми в том же порядке: номера строк совпадают с номерами в списке.</summary>
    private void MirrorItems(System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        switch (args.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Add when args.NewItems is { } added:
                for (var i = 0; i < added.Count; i++) Rows.Insert(args.NewStartingIndex + i, (ListItemNode)added[i]!);
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove when args.OldItems is { } removed:
                foreach (ListItemNode item in removed) Rows.Remove(item);
                break;
            default:
                var keep = SelectedItem;
                Rows.Clear();
                foreach (var item in Items) Rows.Add(item);
                foreach (var item in autoRows) Rows.Add(item);
                SelectedItem = keep;
                break;
        }
    }

    /// <summary>
    /// Пересобрать строки «Авто»: без id, занятых явными записями. Если набор не изменился, строки остаются прежними —
    /// выбор и открытая карточка сохраняются.
    /// </summary>
    private void ShowAuto()
    {
        var visible = AutoElement.Visible(autoAll, Items.Select(i => (i.Item as Tools.C4Gen.Config.ElementEntry)?.Id));
        if (visible.Select(a => a.Fqn).SequenceEqual(autoRows.Select(r => r.Auto!.Fqn), StringComparer.Ordinal)
            && visible.Zip(autoRows).All(x => x.First == x.Second.Auto)) return;
        var selected = SelectedItem?.Auto?.Fqn;
        foreach (var row in autoRows) Rows.Remove(row);
        autoRows.Clear();
        foreach (var auto in visible)
        {
            var row = ListItemNode.ForAuto(auto);
            autoRows.Add(row);
            Rows.Add(row);
        }
        if (selected is not null)
            SelectedItem = autoRows.FirstOrDefault(r => r.Auto!.Fqn == selected);
        OnPropertyChanged(nameof(AutoCount));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>Варианты фильтра по типу: «все типы», service, gateway, frontend…; пусто — у записей нет типа.</summary>
    public IReadOnlyList<string> TypeFilters { get; }
    public bool IsSystems => ItemType == typeof(Tools.C4Gen.Config.SystemConfig);
    public string EmptyText => Rows.Count == 0
        ? IsSystems
            ? "Систем нет. По умолчанию используется название проекта."
            : "Записей нет. Нажмите «＋ Добавить»."
        : "Нет совпадений";

    public bool HasTypeFilter => TypeFilters.Count > 0;

    private string typeFilter = AllTypes;
    public string TypeFilter
    {
        get => typeFilter;
        set
        {
            if (!SetProperty(ref typeFilter, string.IsNullOrWhiteSpace(value) ? AllTypes : value)) return;
            View.Refresh();
            OnPropertyChanged(nameof(NeedsType));
            OnPropertyChanged(nameof(Summary));
        }
    }

    private string? ActiveType => HasTypeFilter && TypeFilter != AllTypes ? TypeFilter : null;

    private string filter = "";
    /// <summary>Поиск по всем полям записи: id, название, вид, способы поиска, статус…</summary>
    public string Filter
    {
        get => filter;
        set
        {
            if (!SetProperty(ref filter, value ?? "")) return;
            View.Refresh();
            OnPropertyChanged(nameof(Summary));
        }
    }

    private bool Matches(ListItemNode item) =>
        (ActiveType is not { } type || (types?.Matches(item.Item, type) ?? string.Equals(item.ItemType, type, StringComparison.OrdinalIgnoreCase)))
        && Filter.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(word => item.SearchText.Contains(word, StringComparison.OrdinalIgnoreCase)
                         || item.Status.Contains(word, StringComparison.OrdinalIgnoreCase)
                         || item.TypeText.Contains(word, StringComparison.OrdinalIgnoreCase));

    public string Summary
    {
        get
        {
            var shown = Items.Count(Matches);
            var auto = autoRows.Count(Matches);
            return $"записей: {Items.Count}" + (autoRows.Count > 0 ? $" · авто: {autoRows.Count}" : "")
                + (shown != Items.Count || auto != autoRows.Count ? $", показано: {shown + auto}" : "");
        }
    }

    // ------------------------------------------------------------ статусы по генерации

    /// <summary>Строка над таблицей: «статусы по генерации 14:32 · после неё конфиг менялся»; null — статусов нет.</summary>
    public string? StatusCaption => statusCaption?.Invoke();
    public bool HasStatusCaption => !string.IsNullOrEmpty(StatusCaption);

    /// <summary>Счётчики точек над таблицей: найдено, не найдено, выключено, новых.</summary>
    public int FoundCount => Count(Tools.C4Gen.Engine.RegistryRowState.Found);
    public int MissingCount => Count(Tools.C4Gen.Engine.RegistryRowState.Missing);
    public int DisabledCount => Count(Tools.C4Gen.Engine.RegistryRowState.Disabled);
    public int NewCount => Count(Tools.C4Gen.Engine.RegistryRowState.New);
    public bool HasStatus => status is not null;

    private int Count(Tools.C4Gen.Engine.RegistryRowState state) => Items.Count(i => i.RowStatus?.State == state);

    /// <summary>
    /// Статусы записей: (запись, номер в списке) → статус. Номер берётся в момент показа — после удаления строк он другой.
    /// Карточки перестраиваются: строки «Найти по» берут «сработал ли» из статуса записи.
    /// </summary>
    public void SetStatus(Func<object, int, RowStatus?>? source, Func<string?>? caption = null)
    {
        status = source;
        statusCaption = caption;
        foreach (var item in Items)
        {
            if (item.Rebuild is not null) item.Node = item.Rebuild();
            item.RefreshHeader();
        }
        View.Refresh();
        RefreshStatus();
    }

    /// <summary>Пересчитать строку и счётчики над таблицей (правка, сохранение).</summary>
    public void RefreshStatus()
    {
        OnPropertyChanged(nameof(StatusCaption));
        OnPropertyChanged(nameof(HasStatusCaption));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(FoundCount));
        OnPropertyChanged(nameof(MissingCount));
        OnPropertyChanged(nameof(DisabledCount));
        OnPropertyChanged(nameof(NewCount));
    }

    protected override void Attached(ListItemNode item) =>
        item.StatusSource = () => status?.Invoke(item.Item, Items.IndexOf(item));

    // ------------------------------------------------------------ карточка

    /// <summary>Закрыть выдвижную карточку (Esc, ✕): выбор снимается, повторный щелчок по той же строке снова откроет её.</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CloseCard() => SelectedItem = null;

    /// <summary>Системы без фильтра сохраняют прежний выбор соседа. При поиске он может быть скрыт.</summary>
    protected override ListItemNode? AfterRemove(int index) =>
        IsSystems && string.IsNullOrWhiteSpace(Filter) ? base.AfterRemove(index) : null;

    public bool NeedsType => HasTypeFilter && ActiveType is null;

    protected override object? CreateItem(string? choice)
    {
        return HasTypeFilter ? CardLayout.Create(ActiveType, choice) : base.CreateItem(choice);
    }

    protected override void ItemChanged(ListItemNode item)
    {
        ShowAuto();   // id записи поменяли: автострока с этим id скрывается или возвращается
        OnPropertyChanged(nameof(Summary));
        RefreshStatus();
    }
}

/// <summary>Типы записей таблицы для фильтра: варианты, совпадение записи с вариантом, шлюзы входят в сервисы.</summary>
public sealed record TableTypes(IReadOnlyList<string> Filters, Func<object, string, bool> Matches);

/// <summary>Что в ячейке колонки таблицы.</summary>
public enum ColumnKind
{
    Text,
    /// <summary>Моноширинный текст (способы поиска, ссылки).</summary>
    Mono,
    /// <summary>Флажок «вкл» записи (IsEnabledItem).</summary>
    Check,
    /// <summary>Точка-статус по последней генерации (StatusKey, подсказка StatusTip).</summary>
    Status,
    /// <summary>id моноширинным и точка «не сохранено» (HasChanges) рядом, 0.7.17.</summary>
    Id,
    IdWithType,
    /// <summary>Моноширинный текст и под ним счётчик связей (LinksText), v74.</summary>
    MonoWithLinks,
}

/// <summary>
/// Колонка таблицы: заголовок, путь привязки (ячейка свойства — «[Title]», свойство строки — «TypeText»), ширина, вид ячейки;
/// Star — увеличенный вес колонки среди растягиваемых, таблица не прокручивается вбок.
/// </summary>
public sealed record TableColumn(string Header, string Path, double Width, ColumnKind Kind = ColumnKind.Text, bool Star = false);

/// <summary>Заготовка элемента списка: подпись и фабрика нового элемента.</summary>
public sealed record ListPreset(string Title, Func<object> Create)
{
    public override string ToString() => Title;
}

public sealed class DictionaryItemNode : ObservableObject
{
    private readonly IDictionary dictionary;
    private readonly EditorContext ctx;
    private string key;

    public DictionaryItemNode(IDictionary dictionary, string key, ObjectNode node, EditorContext ctx)
    {
        this.dictionary = dictionary;
        this.key = key;
        this.ctx = ctx;
        Node = node;
    }

    public ObjectNode Node { get; }

    /// <summary>Ключ словаря. Переименование перекладывает запись.</summary>
    public string Key
    {
        get => key;
        set
        {
            value = (value ?? "").Trim();
            if (value.Length == 0 || value == key || dictionary.Contains(value)) return;
            var item = dictionary[key];
            dictionary.Remove(key);
            dictionary[value] = item;
            key = value;
            OnPropertyChanged();
            ctx.Changed();
        }
    }
}

/// <summary>Словарь объектов: elements (ключ — проект/фронт/id/fqn).</summary>
public sealed partial class DictionaryNode : ConfigNode
{
    private readonly IDictionary dictionary;
    private readonly Type valueType;
    private readonly EditorContext ctx;

    public DictionaryNode(IDictionary dictionary, Type valueType, string name, string? description, EditorContext ctx) : base(name, description)
    {
        this.dictionary = dictionary;
        this.valueType = valueType;
        this.ctx = ctx;
        foreach (DictionaryEntry entry in dictionary)
            Items.Add(Wrap((string)entry.Key, entry.Value!));
        SelectedItem = Items.FirstOrDefault();
    }

    public ObservableCollection<DictionaryItemNode> Items { get; } = [];

    /// <summary>Что означает ключ (атрибут KeyDescription у свойства конфига).</summary>
    public string? KeyDescription { get; init; }
    public bool HasKeyDescription => !string.IsNullOrWhiteSpace(KeyDescription);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private DictionaryItemNode? selectedItem;

    public bool HasSelection => SelectedItem is not null;

    private DictionaryItemNode Wrap(string key, object value) =>
        new(dictionary, key, NodeFactory.BuildObject(value, "", null, ctx), ctx);

    [RelayCommand]
    private void Add()
    {
        var key = "Новый.Проект";
        for (var i = 2; dictionary.Contains(key); i++) key = $"Новый.Проект{i}";
        var value = Activator.CreateInstance(valueType)!;
        dictionary[key] = value;
        var wrapper = Wrap(key, value);
        Items.Add(wrapper);
        SelectedItem = wrapper;
        ctx.Changed();
    }

    [RelayCommand]
    private void Remove()
    {
        // строка «Авто» и прочие строки не из списка конфига не удаляются
        if (SelectedItem is null || !Items.Contains(SelectedItem)) return;
        dictionary.Remove(SelectedItem.Key);
        Items.Remove(SelectedItem);
        SelectedItem = Items.FirstOrDefault();
        ctx.Changed();
    }

    public void Select(string key) =>
        SelectedItem = Items.FirstOrDefault(i => string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase)) ?? SelectedItem;
}

/// <summary>Раздел слева в редакторе: по [Category] свойств верхнего уровня.</summary>
/// <param name="page">Раздел окна, где правится раздел формы (<see cref="Tools.C4Gen.Config.ConfigPlace"/>): «Настройки» или «Качество», «Правила», «Анализаторы».</param>
public sealed class SectionNode(string title, string icon, IReadOnlyList<ConfigNode> nodes, string page = Tools.C4Gen.Config.ConfigPlace.Settings)
    : ObservableObject
{
    public string Title { get; } = title;
    public string Page { get; } = page;
    public string Icon { get; } = icon;
    public IReadOnlyList<ConfigNode> Nodes { get; } = nodes;
    public bool HasOwnScroll => Nodes is [SourceListNode or ObjectTableNode or ViewsNode];

    private bool hasChanges;

    /// <summary>В разделе есть несохранённое (0.7.17) — точка в списке разделов.</summary>
    public bool HasChanges
    {
        get => hasChanges;
        set => SetProperty(ref hasChanges, value);
    }

    private int errorCount;
    private int warningCount;

    /// <summary>Ошибки ссылок в разделе (0.7.7) — красный счётчик в списке разделов.</summary>
    public int ErrorCount
    {
        get => errorCount;
        private set
        {
            if (SetProperty(ref errorCount, value)) OnPropertyChanged(nameof(HasErrors));
        }
    }

    /// <summary>Предупреждения в разделе — жёлтый счётчик.</summary>
    public int WarningCount
    {
        get => warningCount;
        private set
        {
            if (SetProperty(ref warningCount, value)) OnPropertyChanged(nameof(HasWarnings));
        }
    }

    public bool HasErrors => ErrorCount > 0;
    public bool HasWarnings => WarningCount > 0;

    public void SetCounts(int errors, int warnings)
    {
        ErrorCount = errors;
        WarningCount = warnings;
    }
}

public static class NodeFactory
{
    private static readonly Dictionary<(string Type, string Property), string[]> Choices = new()
    {
        [("ResourceConfig", "Owner")] = ["internal", "external"],
        [("ResourceConfig", "Scope")] = ["shared", "perService"],
        [("ElementEntry", "Type")] = ["service", "frontend", "library", "resource", "external"],
        [("ElementEntry", "Role")] = ["module", "gateway"],
        [("ElementEntry", "Boundary")] = ["internal", "external"],
        [("ElementEntry", "Scope")] = ["shared", "perService"],
        [("AdvancedConfig", "CrossServiceDetail")] = ["container", "component"],
    };

    private static readonly Dictionary<string, string> SectionIcons = new()
    {
        ["Общее"] = "Cog",
        ["Источники"] = "FolderSearchOutline",
        ["Системы"] = "Sitemap",
        ["Ресурсы"] = "Database",
        ["Элементы"] = "ShapeOutline",
        ["Акторы"] = "AccountGroupOutline",
        ["Схемы"] = "ViewGridOutline",
        ["Шаблоны"] = "CodeJson",
        ["Именование"] = "FormatLetterCase",
        ["Дополнительно"] = "Tune",
        ["Качество"] = "ShieldCheckOutline",
        ["Анализаторы"] = "PuzzleOutline",
        ["Правила"] = "ScriptTextOutline",
    };

    /// <summary>
    /// Реестр (0.7.16): 6 колонок — флажок, статус-точка, тип (шлюз — gateway), id с точкой «не сохранено», название,
    /// «Найти по» (тянется). Система, вид и роль — в карточке. Три текстовых колонки делят остаток ширины.
    /// </summary>
    private static readonly TableColumn[] RegistryColumns =
    [
        new("", "IsEnabledItem", 36, ColumnKind.Check),
        new("", "StatusKey", 28, ColumnKind.Status),
        new("id / Тип", "[Id]", 150, ColumnKind.IdWithType),
        new("Название", "[Title]", 200),
        new("Найти по", "FindText", 160, ColumnKind.MonoWithLinks, Star: true),
    ];

    /// <summary>Фильтр реестра по типу: gateway — шлюзы (service с role gateway), service — все сервисы.</summary>
    private static readonly TableTypes RegistryTypes = new(
        Tools.C4Gen.Engine.RegistryRows.FilterTypes,
        (item, type) => item is Tools.C4Gen.Config.ElementEntry e && Tools.C4Gen.Engine.RegistryRows.MatchesType(e, type));

    private static readonly TableColumn[] SystemColumns =
    [
        new("id", "[Id]", 150, ColumnKind.Id),
        new("Название", "[Title]", 200, Star: true),
    ];

    /// <summary>Акторы — та же разметка: id с точкой, название, «Работает с» (тянется); описание — в карточке.</summary>
    private static readonly TableColumn[] ActorColumns =
    [
        new("id", "[Id]", 150, ColumnKind.Id),
        new("Название", "[Title]", 200),
        new("Работает с", "[Uses]", 200, ColumnKind.Mono, Star: true),
    ];

    /// <summary>
    /// Разделы формы: по [Category] внутри раздела окна (<see cref="Tools.C4Gen.Config.ConfigPlaces"/>). «Качество», «Правила» и
    /// detectAnalyzers — свои разделы с <see cref="SectionNode.Page"/> не «Настройки»: их показывают «Качество», «Правила», «Анализаторы».
    /// </summary>
    public static IReadOnlyList<SectionNode> BuildSections(object config, EditorContext ctx) =>
        Properties(config.GetType())
            .GroupBy(p => (Tools.C4Gen.Config.ConfigPlaces.Of(p).Page, Category: p.GetCustomAttribute<CategoryAttribute>()?.Category ?? "Общее"))
            .Select(g => new SectionNode(g.Key.Category, SectionIcons.GetValueOrDefault(g.Key.Category, "CircleSmall"),
                g.Select(p => WithPath(BuildProperty(config, p, ctx), DisplayName(p))).OfType<ConfigNode>().ToList(), g.Key.Page))
            .ToList();

    /// <summary>Узел ключа корня знает свой путь в c4gen.json — по нему ставятся точки несохранённого у строк (0.7.17).</summary>
    private static ConfigNode? WithPath(ConfigNode? node, string path)
    {
        if (node is not null) node.JsonPath = path;
        return node;
    }

    /// <summary>Поля объекта; у записи с типом (реестр) — только поля своего типа (<see cref="Tools.C4Gen.Config.ForTypesAttribute"/>).</summary>
    public static ObjectNode BuildObject(object obj, string name, string? description, EditorContext ctx)
    {
        var type = obj.GetType().GetProperty("Type")?.GetValue(obj) as string;
        var by = obj is Tools.C4Gen.Config.ResourceFind find ? find.By : null;
        // значения полей не своего типа остаются в записи; карточка показывает их отдельным блоком с «Очистить»
        var hidden = obj is Tools.C4Gen.Config.ElementEntry entry
            ? Tools.C4Gen.Config.ConfigLinks.HiddenFields(entry)
                .Select(p => new HiddenField(DisplayName(p), HiddenValue(p.GetValue(entry)), () =>
                {
                    Tools.C4Gen.Config.ConfigLinks.Clear(entry, p);
                    ctx.Changed();
                })).ToList()
            : null;
        var result = new ObjectNode(name, description, Properties(obj.GetType())
            .Where(p => Tools.C4Gen.Config.ForTypesAttribute.Applies(p, type))
            .Where(p => Tools.C4Gen.Config.ForFindAttribute.Applies(p, by))
            .Select(p => BuildProperty(obj, p, ctx)).OfType<ConfigNode>().ToList(), hidden);
        if (obj is Tools.C4Gen.Config.ElementEntry or Tools.C4Gen.Config.ActorConfig)
            result.ArrangeCard(obj is Tools.C4Gen.Config.ElementEntry && string.IsNullOrWhiteSpace(type));
        else if (obj is Tools.C4Gen.Config.SystemConfig)
            result.ArrangeDetails("id");
        else if (obj is Tools.C4Gen.Config.ElementLink)
            result.ArrangeDetails("to");
        else if (obj is Tools.C4Gen.Config.SourceConfig)
            result.ArrangeSource();
        return result;
    }

    private static string HiddenValue(object? value) => value switch
    {
        IEnumerable<object> items => string.Join(", ", items.Select(i => i.ToString())),
        _ => value?.ToString() ?? "",
    };

    private static IEnumerable<PropertyInfo> Properties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            // JsonIgnore(WhenWritingDefault) — поле есть в файле, только не пишется пустым (deep у способа поиска)
            .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always })
            .Where(p => p.GetCustomAttribute<BrowsableAttribute>()?.Browsable != false)
            .Where(p => DisplayName(p) != "$schema");

    private static ConfigNode? BuildProperty(object owner, PropertyInfo p, EditorContext ctx)
    {
        var type = p.PropertyType;
        if (owner is Tools.C4Gen.Config.C4GenConfig root && type == typeof(Tools.C4Gen.Config.ViewsConfig))
            return new ViewsNode(root.Views, ctx.Changed);
        var name = DisplayName(p);
        var description = DescriptionOf(p);

        if (type == typeof(string))
            return p.CanWrite ? new ScalarNode(owner, p, ctx, ChoicesFor(p.DeclaringType!.Name, p.Name, ctx)) : null;
        if (type == typeof(bool))
            return p.CanWrite ? new BoolNode(owner, p, ctx) : null;
        if (type == typeof(int))
            return p.CanWrite ? new ScalarNode(owner, p, ctx, null) : null;

        // свободный JSON (analyzers.<id>.settings) — только в c4gen.json руками
        if (typeof(System.Text.Json.Nodes.JsonNode).IsAssignableFrom(type)) return null;

        var value = p.GetValue(owner);
        if (value is null && p.CanWrite && type.IsClass && type.GetConstructor(Type.EmptyTypes) is not null)
        {
            value = Activator.CreateInstance(type);
            p.SetValue(owner, value);
        }
        if (value is null) return null;

        if (value is List<string> strings)
            return new StringListNode(strings, name, description, MaskPreview.BaseOf(p.DeclaringType!, p.Name), ctx);

        // Простые словари — строками «ключ = значение» (quality.rules, advanced.events.publishers):
        // карточка на каждую пару тут только мешает.
        if (value is Dictionary<string, string> map)
        {
            var lines = map.Select(kv => $"{kv.Key} = {kv.Value}").ToList();
            return new StringListNode(lines, name, description + " Формат: ключ = значение, по одному на строку.", MaskBase.None, ctx, items =>
            {
                map.Clear();
                foreach (var (key, val) in items.Select(x => SplitPair(x)).OfType<(string, string)>()) map[key] = val;
            });
        }
        if (value is Dictionary<string, List<string>> multi)
        {
            var lines = multi.Select(kv => $"{kv.Key} = {string.Join(", ", kv.Value)}").ToList();
            return new StringListNode(lines, name, description + " Формат: ключ = значение1, значение2.", MaskBase.None, ctx, items =>
            {
                multi.Clear();
                foreach (var (key, val) in items.Select(x => SplitPair(x)).OfType<(string, string)>())
                    multi[key] = val.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            });
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) && value is IDictionary dict)
            return new DictionaryNode(dict, type.GetGenericArguments()[1], name, description, ctx)
            {
                KeyDescription = p.GetCustomAttribute<Tools.C4Gen.Config.KeyDescriptionAttribute>()?.Description,
            };

        // способы поиска — строками «способ — значение — сработал ли» (0.7.16), без вложенной карточки
        if (value is List<Tools.C4Gen.Config.ResourceFind> finds)
            return new FindListNode(finds, name, description, ctx);

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) && value is IList list)
        {
            var itemType = type.GetGenericArguments()[0];
            if (itemType == typeof(Tools.C4Gen.Config.SystemConfig))
                return new ObjectTableNode(list, itemType, name, description, ctx, SystemColumns);
            // заготовок в реестре нет (решение 16.12): «+» — пустая запись типа из фильтра
            if (itemType == typeof(Tools.C4Gen.Config.ElementEntry))
                return new ObjectTableNode(list, itemType, name, description, ctx, RegistryColumns, RegistryTypes);
            if (itemType == typeof(Tools.C4Gen.Config.ActorConfig))
                return new ObjectTableNode(list, itemType, name, description, ctx, ActorColumns);
            if (itemType == typeof(Tools.C4Gen.Config.SourceConfig))
                return new SourceListNode(list, name, description, ctx);
            return new ObjectListNode(list, itemType, name, description, ctx);
        }

        if (type.IsClass && type.Namespace?.StartsWith("Tools.C4Gen", StringComparison.Ordinal) == true)
            return BuildObject(value, name, description, ctx);

        return null; // прочие типы в конфиге не используются
    }

    /// <summary>
    /// Варианты для поля: постоянные — из таблицы выше; справочные — из справочника видов ресурсов, способов поиска
    /// и манифестов установленных анализаторов. Поле остаётся редактируемым: можно вписать своё.
    /// </summary>
    private static IReadOnlyList<string>? ChoicesFor(string type, string property, EditorContext ctx) => (type, property) switch
    {
        ("ResourceConfig", "Kind") or ("ElementEntry", "Kind") => Tools.C4Gen.Config.ResourceKinds.Load(ctx.ConfigDir).Select(k => k.Id).ToList(),
        ("ResourceFind", "By") => Tools.C4Gen.Config.ResourceFind.Kinds.Select(k => k.Id).ToList(),
        ("ElementLink", "To") => ctx.ElementIds?.Invoke(),
        ("SourceConfig", "Analyzer") => Manifests.Value.Select(m => m.Id).ToList(),
        ("SourceConfig", "Kind") => Manifests.Value.SelectMany(m => m.Sources.Select(x => x.Id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        _ => Choices.GetValueOrDefault((type, property)),
    };

    private static readonly Lazy<IReadOnlyList<Tools.C4Gen.Protocol.AnalyzerManifest>> Manifests =
        new(() => Tools.C4Gen.Orchestration.AnalyzerDiscovery.Installed());

    private static (string, string)? SplitPair(string line)
    {
        var index = line.IndexOf('=');
        if (index <= 0) return null;
        var key = line[..index].Trim();
        var val = line[(index + 1)..].Trim();
        return key.Length == 0 ? null : (key, val);
    }

    /// <summary>Имя как в JSON (camelCase или [JsonPropertyName]) — совпадает с документацией и c4gen.json.</summary>
    public static string DisplayName(PropertyInfo p) =>
        p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? char.ToLowerInvariant(p.Name[0]) + p.Name[1..];

    public static string? DescriptionOf(PropertyInfo p) => p.GetCustomAttribute<DescriptionAttribute>()?.Description;
}
