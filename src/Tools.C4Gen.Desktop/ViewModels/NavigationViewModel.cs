using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Раздел окна (пункт левой панели). Вкладка содержимого помечена тем же значением (Tag), порядок в разметке не важен.</summary>
public enum NavPage
{
    Profile,
    Settings,
    Catalogs,
    Rules,
    Analyzers,
    Schema,
    Model,
    Changes,
    Problems,
    Quality,
    Log,
}

/// <summary>Вкладка внутри «Модели»: бывшие «Результат», «Элементы», «Связи».</summary>
public enum ModelView
{
    Summary,
    Elements,
    Relations,
}

/// <summary>Чего пункту нужно, чтобы открыться.</summary>
public enum NavNeeds
{
    Nothing,
    Profile,
    Result,
}

/// <summary>Пункт левой панели.</summary>
public sealed partial class NavItem : ObservableObject
{
    private readonly Action<NavPage> select;

    public NavItem(NavPage page, string title, string icon, NavNeeds needs, Action<NavPage> select)
    {
        Page = page;
        Title = title;
        Icon = icon;
        Needs = needs;
        this.select = select;
    }

    public NavPage Page { get; }
    public string Title { get; }

    /// <summary>Имя иконки MaterialDesign (PackIconKind).</summary>
    public string Icon { get; }

    public NavNeeds Needs { get; }

    [ObservableProperty]
    private bool isEnabled;

    /// <summary>Отмечен в панели; отметка пользователем открывает раздел.</summary>
    [ObservableProperty]
    private bool isSelected;

    /// <summary>Счётчик на иконке («Проблемы»); null — без счётчика.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    private string? badge;

    public bool HasBadge => !string.IsNullOrEmpty(Badge);

    /// <summary>Точка «здесь есть несохранённое» — заполняет полоса состояния (0.7.17).</summary>
    [ObservableProperty]
    private bool hasChanges;

    partial void OnIsSelectedChanged(bool value)
    {
        if (value) select(Page);
    }
}

public sealed record NavGroup(string Title, IReadOnlyList<NavItem> Items);

/// <summary>
/// Навигация окна (0.7.19): группы «Настроить / Смотреть / Чинить», текущий раздел и вкладка «Модели». Переходы — только через
/// <see cref="Open(NavPage)"/> и <see cref="OpenModel(ModelView, bool?)"/>; номеров вкладок в коде нет.
/// </summary>
public sealed partial class NavigationViewModel : ObservableObject
{
    public NavigationViewModel()
    {
        NavItem Make(NavPage page, string title, string icon, NavNeeds needs) => new(page, title, icon, needs, p => Current = p);
        Groups =
        [
            new("Настроить",
            [
                Make(NavPage.Profile, "Профиль", "FolderAccountOutline", NavNeeds.Nothing),
                Make(NavPage.Settings, "Настройки", "FileCogOutline", NavNeeds.Profile),
                Make(NavPage.Catalogs, "Справочники", "BookOpenVariant", NavNeeds.Profile),
                Make(NavPage.Rules, "Правила", "ScriptTextOutline", NavNeeds.Profile),
                Make(NavPage.Analyzers, "Анализаторы", "PuzzleOutline", NavNeeds.Profile),
            ]),
            new("Смотреть",
            [
                Make(NavPage.Schema, "Схема", "EyeOutline", NavNeeds.Result),
                Make(NavPage.Model, "Модель", "ShapeOutline", NavNeeds.Profile),
                Make(NavPage.Changes, "Изменения", "SourceBranch", NavNeeds.Profile),
            ]),
            new("Чинить",
            [
                Make(NavPage.Problems, "Проблемы", "AlertCircleOutline", NavNeeds.Result),
                Make(NavPage.Quality, "Качество", "ShieldCheckOutline", NavNeeds.Result),
                Make(NavPage.Log, "Журнал", "TextBoxOutline", NavNeeds.Nothing),
            ]),
        ];
        Items = Groups.SelectMany(g => g.Items).ToList();
        Update(hasProfile: false, hasResult: false);
        Item(NavPage.Profile).IsSelected = true;
    }

    public IReadOnlyList<NavGroup> Groups { get; }
    public IReadOnlyList<NavItem> Items { get; }

    public NavItem Item(NavPage page) => Items.First(i => i.Page == page);

    [ObservableProperty]
    private NavPage current = NavPage.Profile;

    /// <summary>Вкладка «Модели».</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelViewIndex))]
    private ModelView modelView = ModelView.Summary;

    /// <summary>Для чипов вкладок «Модели» (ListBox.SelectedIndex).</summary>
    public int ModelViewIndex
    {
        get => (int)ModelView;
        set
        {
            if (value >= 0) ModelView = (ModelView)value;
        }
    }

    public IReadOnlyList<string> ModelViews { get; } = ["Сводка", "Элементы", "Связи"];

    /// <summary>Раздел открыт (сменился <see cref="Current"/>): поднять сервер схемы, перечитать снимки, анализаторы и т. п.</summary>
    public event Action<NavPage>? Opened;

    /// <summary>«Модель» открыта на вкладке: фильтр «только догадки» у связей — null не трогает.</summary>
    public event Action<ModelView, bool?>? ModelViewRequested;

    [RelayCommand]
    public void Open(NavPage page) => Current = page;

    /// <summary>Перейти на вкладку «Модели» (плитки «Сводки»): у связей — фильтр «только догадки».</summary>
    public void OpenModel(ModelView view, bool? onlyInferred = null)
    {
        ModelView = view;
        ModelViewRequested?.Invoke(view, onlyInferred);
        Current = NavPage.Model;
    }

    partial void OnCurrentChanged(NavPage value)
    {
        foreach (var item in Items) item.IsSelected = item.Page == value;
        Opened?.Invoke(value);
    }

    /// <summary>Доступность пунктов: без профиля открыты «Профиль» и «Журнал», без генерации — то, что не смотрит на модель.</summary>
    public void Update(bool hasProfile, bool hasResult)
    {
        if (!hasResult) ModelView = ModelView.Summary;
        foreach (var item in Items)
            item.IsEnabled = item.Needs switch
            {
                NavNeeds.Profile => hasProfile,
                NavNeeds.Result => hasResult,
                _ => true,
            };
        // открытый раздел стал недоступен (сменили профиль, результат сброшен) — не оставлять пустую страницу
        if (!Item(Current).IsEnabled) Current = hasProfile ? NavPage.Settings : NavPage.Profile;
    }

    /// <summary>Раздел окна для места ключа конфига (<see cref="ConfigPlaces"/>).</summary>
    public static NavPage PageOf(ConfigPlace place) => place.Page switch
    {
        ConfigPlace.Quality => NavPage.Quality,
        ConfigPlace.Rules => NavPage.Rules,
        ConfigPlace.Analyzers => NavPage.Analyzers,
        _ => NavPage.Settings,
    };

    /// <summary>Раздел окна по названию раздела формы («Элементы», «Качество», «Правила»…) — для ссылок c4gen:config/&lt;раздел&gt;.</summary>
    public static NavPage PageOfSection(string section) => section switch
    {
        "Качество" => NavPage.Quality,
        "Правила" => NavPage.Rules,
        "Анализаторы" => NavPage.Analyzers,
        "Справочники" => NavPage.Catalogs,
        _ => NavPage.Settings,
    };

    /// <summary>Тема справки (F1) для раздела; в «Настройках» — по разделу формы.</summary>
    public static string HelpTopic(NavPage page, string? settingsSection) => page switch
    {
        NavPage.Settings => HelpViewModel.TopicForSection(settingsSection),
        NavPage.Catalogs => "20-catalogs",
        NavPage.Rules => "18-rules",
        NavPage.Analyzers => "17-analyzers",
        NavPage.Schema or NavPage.Changes => "15-changes",
        NavPage.Model => "02-c4",
        NavPage.Problems => "11-problems",
        NavPage.Quality => "16-quality",
        _ => "01-start",
    };
}
