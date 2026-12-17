using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Desktop.ViewModels;

public sealed record IssueAction(string Label, IRelayCommand Command);

/// <summary>Пункт отчёта «что требует внимания» с действиями «исправить в конфиге».</summary>
public sealed partial class IssueItem : ObservableObject
{
    public required string Category { get; init; }
    public required string Icon { get; init; }
    public required string Title { get; init; }
    public string? Detail { get; init; }
    public List<IssueAction> Actions { get; } = [];
    public bool HasActions => Actions.Count > 0;

    /// <summary>Действие применено (в конфиг, до сохранения и перезапуска).</summary>
    [ObservableProperty]
    private bool isResolved;
}

/// <summary>Отчёт worker → пункты с действиями. Действия меняют конфиг в редакторе; несохранённое видно в полосе состояния (0.7.17).</summary>
public static class IssueBuilder
{
    public static List<IssueItem> Build(GenerateResult r, ConfigEditorViewModel editor, Action<string> notify)
    {
        var elements = r.Elements.GroupBy(e => e.Fqn).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        string TitleOf(string fqn) => elements.TryGetValue(fqn, out var e) ? e.Title : fqn;
        string? ProjectOf(string fqn) => elements.TryGetValue(fqn, out var e) ? e.Project : null;
        var issues = r.Issues;
        var items = new List<IssueItem>();

        void Act(IssueItem item, string label, Action<C4GenConfig> change, string section, string? key, string message) =>
            item.Actions.Add(new IssueAction(label, new RelayCommand(() =>
            {
                editor.Apply(change, section);
                editor.Reveal(section, key);
                item.IsResolved = true;
                notify(message + " — не сохранено: «Сохранить и сгенерировать» внизу окна или F5.");
            })));

        // ---- найдено догадкой: подтвердить или исключить
        foreach (var match in issues.Inferred.Where(m => !m.Auto).OrderBy(m => m.Target))
        {
            var project = ProjectOf(match.Target);
            var hint = match.Host ?? match.Client;
            var item = new IssueItem
            {
                Category = "Догадки", Icon = "HelpCircleOutline",
                Title = $"{match.Container} → {TitleOf(match.Target)}",
                Detail = $"Найдено по похожему имени «{match.Client}»{(match.Host is null ? "" : $", хост {match.Host}")}.",
            };
            if (project is not null)
                Act(item, "Подтвердить", c => ConfigEdits.AddHost(c, project, hint), "Элементы", project, $"elements[{project}]: адрес {hint}");
            Act(item, "Не он — исключить", c => ConfigEdits.Exclude(c, match.Client), "Элементы", ConfigEdits.ExcludedId(match.Client), $"выключенный ресурс {ConfigEdits.ExcludedId(match.Client)}: {match.Client}");
            items.Add(item);
        }

        // ---- внешние системы, созданные автоматически
        foreach (var group in issues.Inferred.Where(m => m.Auto).GroupBy(m => m.Target).OrderBy(g => g.Key))
        {
            var id = group.Key.Contains('.') ? group.Key[(group.Key.LastIndexOf('.') + 1)..] : group.Key;
            var title = TitleOf(group.Key);
            var clients = group.Select(m => m.Client).Distinct().ToList();
            var hosts = group.Select(m => m.Host).OfType<string>().Distinct().ToList();
            var item = new IssueItem
            {
                Category = "Внешние системы", Icon = "Earth",
                Title = $"«{title}» создана автоматически",
                Detail = $"Вызывают: {string.Join(", ", group.Select(m => m.Container).Distinct())}. Признаки: {string.Join(", ", clients.Concat(hosts))}.",
            };
            Act(item, "Описать в реестре", c => ConfigEdits.AddExternal(c, id, title, clients, hosts), "Элементы", id, $"elements[{id}] (external)");
            Act(item, "Исключить", c => clients.ForEach(x => ConfigEdits.Exclude(c, x)), "Элементы", null, $"выключенные ресурсы: {string.Join(", ", clients)}");
            items.Add(item);
        }

        // ---- неоднозначные: выбрать сервис
        foreach (var a in issues.Ambiguous)
        {
            var item = new IssueItem
            {
                Category = "Неоднозначно", Icon = "CallSplit",
                Title = $"{a.Container} → «{a.Reference}»: несколько кандидатов",
                Detail = "Связь не нарисована. Выберите сервис — адрес запишется ему в реестр «Элементы».",
            };
            foreach (var candidate in a.Candidates.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var project = ProjectOf(candidate);
                if (project is null) continue;
                Act(item, $"Это {TitleOf(candidate)}", c => ConfigEdits.AddHost(c, project, a.Reference), "Элементы", project, $"elements[{project}]: адрес {a.Reference}");
            }
            items.Add(item);
        }

        // ---- событие создаётся только в общей библиотеке — кто издатель?
        foreach (var group in issues.SharedPublishers.GroupBy(p => p.Message))
        {
            var first = group.First();
            var candidates = group.SelectMany(p => p.Candidates.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).Distinct().ToList();
            var item = new IssueItem
            {
                Category = "События", Icon = "EmailAlertOutline",
                Title = $"Кто публикует {first.Message}?",
                Detail = $"Событие создаётся только в общей библиотеке {first.Library} ({first.Evidence}), а её подключают несколько сервисов. Выберите издателя — он запишется в advanced.events.publishers.",
            };
            foreach (var candidate in candidates)
                Act(item, candidate, c => ConfigEdits.SetPublisher(c, first.Message, candidate), "Общее", null, $"analyzers.dotnet.settings.events.publishers[{first.Message}] += {candidate}");
            items.Add(item);
        }

        // ---- без адресата
        foreach (var issue in issues.UnresolvedHttp)
        {
            var baseName = Naming.ClientBaseName(issue.Client);
            var id = Ids.ToId(baseName.Length > 0 ? baseName : issue.Client);
            var item = new IssueItem
            {
                Category = "Без адресата", Icon = "LanDisconnect",
                Title = $"{issue.Container}: {issue.Client}",
                Detail = $"{issue.Origin} (проект {issue.Project}). Адрес — localhost/IP или не похож ни на один сервис.",
            };
            Act(item, "Внешняя система", c => ConfigEdits.AddExternal(c, id, baseName, [issue.Client], []), "Элементы", id, $"elements[{id}] (external)");
            Act(item, "Исключить", c => ConfigEdits.Exclude(c, issue.Client), "Элементы", ConfigEdits.ExcludedId(issue.Client), $"выключенный ресурс {ConfigEdits.ExcludedId(issue.Client)}: {issue.Client}");
            items.Add(item);
        }

        // ---- справочно
        foreach (var (front, paths) in issues.UnmatchedFrontendCalls)
            items.Add(new IssueItem
            {
                Category = "Фронты", Icon = "WebOff",
                Title = $"{front}: пути без адресата ({paths.Count})",
                Detail = string.Join(Environment.NewLine, paths.Take(20)) + Environment.NewLine +
                         "Нужен маршрут шлюза (UpstreamPath) или openapi-спека сервиса (openApi в настройках .NET / копия у фронта).",
            });
        foreach (var (message, publishers) in issues.UnconsumedMessages)
            items.Add(new IssueItem { Category = "События", Icon = "EmailArrowRightOutline", Title = $"{message}: публикуется, потребителя нет", Detail = string.Join(", ", publishers) });
        foreach (var (message, consumers) in issues.UnpublishedMessages)
            items.Add(new IssueItem { Category = "События", Icon = "EmailArrowLeftOutline", Title = $"{message}: обрабатывается, издателя нет", Detail = string.Join(", ", consumers) });
        foreach (var (service, clients) in issues.UnmatchedGrpcClients)
            items.Add(new IssueItem { Category = "gRPC", Icon = "Connection", Title = $"gRPC-клиент {service} без сервера", Detail = string.Join(", ", clients) });
        foreach (var warning in issues.Warnings)
            items.Add(new IssueItem { Category = "Предупреждения", Icon = "AlertOutline", Title = warning });

        return items;
    }
}

/// <summary>Типовые правки конфига из отчёта и мастера: подсказка хоста, внешняя система, исключение.</summary>
public static class ConfigEdits
{
    /// <summary>Адрес сервиса — способ section у записи сервиса: значение с этим адресом в чужом конфиге — вызов сервиса.</summary>
    public static void AddHost(C4GenConfig c, string project, string host)
    {
        var entry = ElementRegistry.FindOrAdd(c.Elements, project, ElementEntry.Service);
        if (!string.IsNullOrWhiteSpace(host)) ResourceFind.AddTo(entry.Find, ResourceFind.ForAddress(host));
    }

    /// <summary>Внешняя система: имена клиентов — способ code, адреса — способ section.</summary>
    public static void AddExternal(C4GenConfig c, string id, string title, IEnumerable<string> routes, IEnumerable<string> hosts)
    {
        var resource = ElementRegistry.FindOrAddResource(c.Elements, id, ElementEntry.External, title);
        foreach (var route in routes.Where(r => !string.IsNullOrWhiteSpace(r))) ResourceFind.AddTo(resource.Find, ResourceFind.ForClient(route));
        foreach (var host in hosts.Where(h => !string.IsNullOrWhiteSpace(h))) ResourceFind.AddTo(resource.Find, ResourceFind.ForAddress(host));
    }

    /// <summary>id выключенного ресурса для клиента или хоста: «SeqClient» → seqclient.</summary>
    public static string ExcludedId(string dependency) => Tools.C4Gen.Util.Ids.ToId(dependency.Trim('*', '?', ' '));

    public static void AddUnique(List<string> list, string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
    }

    /// <summary>Не показывать зависимость: выключенный ресурс, который узнаёт её по имени клиента и адресу.</summary>
    public static void Exclude(C4GenConfig c, string dependency)
    {
        var id = ExcludedId(dependency);
        if (id.Length == 0) return;
        var resource = ElementRegistry.FindOrAddResource(c.Elements, id, ElementEntry.External, dependency);
        resource.Enabled = false;
        ResourceFind.AddTo(resource.Find, ResourceFind.ForClient(dependency));
        ResourceFind.AddTo(resource.Find, ResourceFind.ForAddress(dependency));
    }

    /// <summary>Явный издатель события — настройка .NET (analyzers.dotnet.settings.events.publishers).</summary>
    public static void SetPublisher(C4GenConfig c, string message, string project)
    {
        if (!c.Analyzers.TryGetValue("dotnet", out var dotnet)) c.Analyzers["dotnet"] = dotnet = new AnalyzerConfig();
        dotnet.Settings ??= new System.Text.Json.Nodes.JsonObject();
        if (dotnet.Settings["events"] is not System.Text.Json.Nodes.JsonObject events) dotnet.Settings["events"] = events = new System.Text.Json.Nodes.JsonObject();
        if (events["publishers"] is not System.Text.Json.Nodes.JsonObject publishers) events["publishers"] = publishers = new System.Text.Json.Nodes.JsonObject();
        if (publishers[message] is not System.Text.Json.Nodes.JsonArray list) publishers[message] = list = new System.Text.Json.Nodes.JsonArray();
        if (!list.Any(x => string.Equals(x?.ToString(), project, StringComparison.OrdinalIgnoreCase))) list.Add((System.Text.Json.Nodes.JsonNode?)project);
        // и в разобранные соглашения — чтобы следующая генерация без перезагрузки конфига видела то же
        if (!c.Advanced.Events.Publishers.TryGetValue(message, out var parsed)) c.Advanced.Events.Publishers[message] = parsed = [];
        AddUnique(parsed, project);
    }

    /// <summary>Хозяин библиотеки: её события и HTTP — только у него.</summary>
    public static void SetOwner(C4GenConfig c, string library, string owner)
    {
        ElementRegistry.FindOrAdd(c.Elements, library, ElementEntry.Library).Owner = owner;
    }
}
