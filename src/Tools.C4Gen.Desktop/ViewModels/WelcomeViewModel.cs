using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

public sealed partial class FirstStepItem : ObservableObject
{
    public required string Title { get; init; }

    [ObservableProperty]
    private string detail = "";

    [ObservableProperty]
    private bool isDone;

    /// <summary>Шаг не выполнен из-за окружения (нет SDK, нет Node.js) — подсветить.</summary>
    [ObservableProperty]
    private bool isProblem;
}

/// <summary>
/// Приветствие: вход в мастер (свой репозиторий),
/// «Первые шаги» с проверкой окружения и ссылки в справку для тех, кому C4 в новинку.
/// </summary>
public sealed partial class WelcomeViewModel : ObservableObject
{
    private readonly MainViewModel main;

    public WelcomeViewModel(MainViewModel main)
    {
        this.main = main;
        var steps = main.Settings.FirstSteps;
        Steps.Add(sdk);
        Steps.Add(new FirstStepItem { Title = "Создать профиль", Detail = "Мастер «Открыть свой репозиторий»", IsDone = main.Profiles.Count > 0 });
        Steps.Add(new FirstStepItem { Title = "Ответить на спорные места", Detail = "Шаг мастера или вкладка «Проблемы» — кнопки правят конфиг", IsDone = steps.QuestionsReviewed });
        Steps.Add(preview);
        preview.IsDone = steps.PreviewOpened;
        Steps.Add(new FirstStepItem { Title = "Добавить c4gen check в CI", Detail = "Схема не отстанет от кода", IsDone = steps.CiCopied });
        _ = CheckEnvironmentAsync();
    }

    private readonly FirstStepItem sdk = new() { Title = "Установить .NET 10 SDK", Detail = "Проверяем…" };
    private readonly FirstStepItem preview = new() { Title = "Открыть схему", Detail = "Проверяем Node.js…" };

    public ObservableCollection<FirstStepItem> Steps { get; } = [];
    public string Progress => $"· {Steps.Count(s => s.IsDone)} из {Steps.Count}";

    public event Action? CloseRequested;

    public bool ShowOnStartup
    {
        get => main.Settings.ShowWelcome;
        set
        {
            main.Settings.ShowWelcome = value;
            ProfileStore.Save(main.Settings);
        }
    }

    private async Task CheckEnvironmentAsync()
    {
        var dotnet = await EnvironmentCheck.DotnetSdkAsync();
        sdk.IsDone = dotnet.Found;
        sdk.IsProblem = !dotnet.Found;
        sdk.Detail = dotnet.Detail;

        var node = await EnvironmentCheck.NodeAsync();
        preview.IsProblem = !node.Found;
        preview.Detail = node.Found ? $"{node.Detail} — для вкладки «Схема» (LikeC4 c4gen поставит сам)" : node.Detail;
        OnPropertyChanged(nameof(Progress));
    }

    /// <summary>Закрыть приветствие, затем выполнить действие — уже вне его модального цикла.</summary>
    private void CloseThen(Action action)
    {
        CloseRequested?.Invoke();
        System.Windows.Application.Current.Dispatcher.BeginInvoke(action);
    }

    [RelayCommand]
    private void OpenRepository()
    {
        CloseThen(() => main.StartWizard());
    }

    [RelayCommand]
    private void Help(string? topic) => main.ShowHelp(topic ?? "01-start");
}
