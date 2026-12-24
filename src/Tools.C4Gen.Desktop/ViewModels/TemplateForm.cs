using System.ComponentModel;
using System.Text.RegularExpressions;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Запрос к worker: list, plan или write.</summary>
public delegate Task<TemplateReply> TemplateRequest(string mode, string? name, IReadOnlyDictionary<string, string>? values, CancellationToken ct);

/// <summary>Поле формы: {{имя}} обязательно, {{...место}} заполнено значением по умолчанию.</summary>
public sealed class TemplateField(TemplateParameterDto parameter, string initial, Action changed) : INotifyPropertyChanged
{
    private string current = initial;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name => parameter.Name;
    public bool IsRequired => parameter.Default is null;
    /// <summary>По project worker находит папку: имя или путь от профиля.</summary>
    public bool IsFolder => IsRequired && Name == "project";
    public string Label => IsFolder ? "project · папка проекта: имя или путь от профиля" : Name;

    public string Value
    {
        get => current;
        set
        {
            if (current == value) return;
            current = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            changed();
        }
    }
}

/// <summary>
/// Форма «Файл из шаблона» (v84, макет 31): поля шаблона, путь и текст до записи. Подставляет, проверяет и пишет worker;
/// форма только собирает значения и не даёт записать то, что ещё не показано.
/// </summary>
public sealed class TemplateForm(TemplateRequest request, int delay = 250) : INotifyPropertyChanged, IDisposable
{
    private readonly Dictionary<string, string> entered = [];
    private CancellationTokenSource? planning;
    private TemplateDto? selected;
    private string newLine = "\n";

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<TemplateDto> Templates { get; private set; } = [];
    public IReadOnlyList<TemplateField> Required { get; private set; } = [];
    public IReadOnlyList<TemplateField> Optional { get; private set; } = [];
    public bool HasOptional => Optional.Count > 0;

    /// <summary>Путь будущего файла от папки профиля.</summary>
    public string FilePath { get; private set; } = "";
    public string Text { get; private set; } = "";
    public string Message { get; private set; } = "";
    /// <summary>ok, wait, warn, error.</summary>
    public string Tone { get; private set; } = "wait";
    public bool IsCreating { get; private set; }
    public bool CanCreate => Tone == "ok" && !IsCreating;
    public bool CanEdit => !IsCreating;

    /// <summary>Последний расчёт пути и текста.</summary>
    public Task Planning { get; private set; } = Task.CompletedTask;

    public TemplateDto? Selected
    {
        get => selected;
        set
        {
            // при замене списка поле выбора само сбрасывает значение
            if (value is null || value == selected) return;
            selected = value;
            newLine = "\n";
            // то же имя в другом шаблоне: введённое остаётся
            var fields = value.Parameters.Select(p =>
                new TemplateField(p, entered.GetValueOrDefault(p.Name, p.Default ?? ""), Changed)).ToList();
            Required = fields.Where(f => f.IsRequired).ToList();
            Optional = fields.Where(f => !f.IsRequired).ToList();
            FilePath = Text = "";
            Notify();
            Plan();
        }
    }

    /// <param name="name">Какой шаблон выбрать; null — первый.</param>
    /// <param name="exact">Форму открыли у этого шаблона: другой вместо него не подставлять.</param>
    public async Task LoadAsync(string? name, bool exact = false)
    {
        Show("wait", "Читаю шаблоны…");
        try
        {
            Templates = (await request("list", null, null, CancellationToken.None)).Templates;
        }
        catch (Exception ex)
        {
            Show("error", ex.Message);
            return;
        }
        Notify(); // сначала список, потом выбор в нём
        var match = Templates.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is null && exact && name is not null)
            Show("warn", $"По шаблону {name} файл не создать: включите его и добавьте path в блок template.");
        else if (Templates.Count == 0)
            Show("warn", "Нет включённых шаблонов с path. Добавьте в блок template путь, например path = \"{{project_dir}}/{{event}}Handler.cs\".");
        else Selected = match ?? Templates[0];
    }

    /// <summary>Создать файл с показанными значениями. false — не создан, причина в <see cref="Message"/>.</summary>
    public async Task<bool> CreateAsync()
    {
        if (!CanCreate || Selected is not { } template) return false;
        IsCreating = true;
        Notify();
        try
        {
            var reply = await request("write", template.Name, Values(), CancellationToken.None);
            Show(reply);
            return reply.Written;
        }
        catch (Exception ex)
        {
            Show("error", ex.Message);
            return false;
        }
        finally
        {
            IsCreating = false;
            Notify();
        }
    }

    private void Changed()
    {
        foreach (var field in Required.Concat(Optional)) entered[field.Name] = field.Value;
        Plan();
    }

    /// <summary>Значения с переводами строк как в шаблоне: поле ввода Windows всегда даёт CRLF.</summary>
    private Dictionary<string, string> Values() =>
        Required.Concat(Optional).ToDictionary(f => f.Name, f => f.Value.ReplaceLineEndings(newLine));

    private void Plan()
    {
        planning?.Cancel();
        planning = null;
        if (Selected is not { } template) return;
        var missing = Required.Where(f => string.IsNullOrWhiteSpace(f.Value)).Select(f => f.Name).ToList();
        if (template.Problems.Count > 0 || missing.Count > 0)
        {
            FilePath = Text = "";
            if (template.Problems.Count > 0) Show("error", string.Join(Environment.NewLine, template.Problems));
            else Show("warn", $"Заполните: {string.Join(", ", missing)}.");
            return;
        }
        Show("wait", "Проверяю…");
        planning = new CancellationTokenSource();
        Planning = PlanAsync(template.Name, planning.Token);
    }

    private async Task PlanAsync(string name, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            var reply = await request("plan", name, Values(), ct);
            if (ct.IsCancellationRequested) return;
            var ending = reply.Text.Contains("\r\n") ? "\r\n" : "\n";
            if (ending != newLine)
            {
                newLine = ending;
                if (Values().Values.Any(v => v.Contains('\n'))) reply = await request("plan", name, Values(), ct);
                if (ct.IsCancellationRequested) return;
            }
            Show(reply);
        }
        catch (OperationCanceledException)
        {
            // значения изменились: идёт следующий расчёт
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Show("error", ex.Message);
        }
    }

    private void Show(TemplateReply reply)
    {
        FilePath = reply.Path;
        Text = reply.Text;
        if (reply.Problems.Count > 0) Show("error", string.Join(Environment.NewLine, reply.Problems));
        else Show("ok", "Файл соответствует структуре, путь свободен.");
    }

    private void Show(string tone, string message)
    {
        Tone = tone;
        // worker называет параметры как в командной строке
        Message = Regex.Replace(message, @"--(\w+)", "«$1»");
        Notify();
    }

    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public void Dispose() => planning?.Cancel();
}
