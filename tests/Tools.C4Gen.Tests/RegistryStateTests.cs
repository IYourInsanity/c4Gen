using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

/// <summary>«Найдено N новых»: реестр против модели — статусы записей, новые элементы, пополнение. Без SDK.</summary>
public class RegistryStateTests
{
    private const string Config = """
        {
          "elements": [
            { "type": "service", "id": "payments", "find": [ { "by": "project", "value": "Acme.Payments.Api" } ] },
            { "type": "service", "find": [ { "by": "project", "value": "Acme.Gone.Api" } ] },
            { "type": "service", "enabled": false, "find": [ { "by": "project", "value": "Acme.Seeder" } ] },
            { "type": "resource", "id": "redis" },
            { "type": "resource", "id": "rabbitmq" }
          ],
          "actors": [ { "id": "client", "uses": [ { "to": "payments" } ] } ]
        }
        """;

    private static EngineResult Result(string json = Config)
    {
        var model = new C4Model { Title = "Acme" };
        var system = model.AddRoot("acme", "system", "Acme");
        var payments = system.AddChild("payments", "container", "Payments");
        payments.Metadata["project"] = "Acme.Payments.Api";
        var domain = payments.AddChild("domain", "component", "Domain");
        domain.Metadata["project"] = "Acme.Payments.Domain";
        payments.AddChild("handlers", "component", "Handlers"); // слой без проекта — не элемент реестра
        var own = payments.AddChild("api", "component", "Api");          // собственный проект сервиса — его описывает запись сервиса
        own.Metadata["project"] = "Acme.Payments.Api";
        var history = system.AddChild("history", "container", "History");
        history.Metadata["project"] = "Acme.History.Api";
        var portal = system.AddChild("portal", "container", "portal");
        portal.Tags.Add("frontend");
        model.ElementKeys[portal.Fqn] = ["@acme/portal", "apps/portal", "node:portal"];
        var shared = model.AddRoot("shared_libs", "libraries", "Shared libraries").AddChild("contracts", "library", "Contracts");
        shared.Metadata["project"] = "Acme.Contracts";

        var redis = model.AddRoot("redis", "cache", "Redis");
        model.ResourceIds[redis.Fqn] = "redis";
        var kafka = model.AddRoot("kafka", "queue", "Kafka");
        model.ResourceIds[kafka.Fqn] = "kafka";
        model.PerServiceResources.Add("postgres");
        var client = model.AddRoot("client", "actor", "Клиент");
        model.ResourceIds[client.Fqn] = "client";
        var scoring = model.AddRoot("scoring", "external_system", "Scoring");
        scoring.Tags.Add("auto");

        var diag = new Diagnostics();
        diag.InferredMatches.Add(new InferredMatch("Payments", "ScoringClient", "scoring.local", scoring.Fqn, Auto: true));
        diag.InferredMatches.Add(new InferredMatch("Payments", "HistoryClient", "history-svc", history.Fqn, Auto: false));

        return new EngineResult
        {
            RootDir = "/repo",
            OutputDir = "/repo/docs/c4",
            Config = C4GenConfig.Parse(json, "/repo"),
            Model = model,
            Diagnostics = diag,
            Projects = new Dictionary<string, ProjectInfo>(),
            Solutions = [],
            Changes = [],
        };
    }

    [Fact]
    public void Entries_get_status_found_missing_disabled()
    {
        var state = RegistryState.Compute(Result());

        Assert.Equal(5, state.Entries.Count);
        Assert.Equal(RegistryEntryState.Found, state.Entries[0].Status);
        Assert.Equal("acme.payments", state.Entries[0].Element);
        Assert.Equal(RegistryEntryState.Missing, state.Entries[1].Status);       // проекта нет — «не найден в последней генерации»
        Assert.Equal(RegistryEntryState.Disabled, state.Entries[2].Status);      // выключен намеренно, не «не найден»
        Assert.Equal(RegistryEntryState.Found, state.Entries[3].Status);
        Assert.Equal("redis", state.Entries[3].Element);
        Assert.Equal(RegistryEntryState.Missing, state.Entries[4].Status);       // ресурса нет в модели
        Assert.Equal(2, state.MissingCount);
        Assert.Equal(4, state.Entries[4].Index);
    }

    [Fact]
    public void New_elements_are_those_without_a_registry_entry()
    {
        var state = RegistryState.Compute(Result());
        var byFqn = state.New.ToDictionary(c => c.Fqn);

        Assert.DoesNotContain("acme.payments", byFqn.Keys);                     // есть запись
        Assert.DoesNotContain("acme.payments.handlers", byFqn.Keys);            // слой без проекта
        Assert.DoesNotContain("acme.payments.api", byFqn.Keys);                 // собственный проект сервиса
        Assert.DoesNotContain("client", byFqn.Keys);                            // актор — раздел «Акторы»
        Assert.DoesNotContain("redis", byFqn.Keys);                             // ресурс уже в реестре

        var history = byFqn["acme.history"];
        Assert.Equal(ElementEntry.Service, history.Entry.Type);
        Assert.Equal("history", history.Entry.Id);
        Assert.Equal("History", history.Entry.Title);
        Assert.True(history.Suggested);
        Assert.Contains("Acme.History.Api", history.Entry.ProjectKeys);
        Assert.Contains(history.Entry.Find, f => f.By == ResourceFind.Section && f.Path == "**" && f.Value == "*history-svc*"); // догадка → адрес с пометкой
        Assert.Single(history.Notes);

        var portal = byFqn["acme.portal"];
        Assert.Equal(ElementEntry.Frontend, portal.Entry.Type);
        Assert.Equal(new[] { "@acme/portal" }, portal.Entry.ProjectKeys);       // ключ другого анализатора: имя единицы

        var domain = byFqn["acme.payments.domain"];
        Assert.Equal(ElementEntry.Library, domain.Entry.Type);                  // проект внутри сервиса — библиотека
        Assert.False(domain.Suggested);                                         // библиотеки — без флажка по умолчанию
        Assert.False(byFqn["shared_libs.contracts"].Suggested);

        var kafka = byFqn["kafka"];
        Assert.Equal(ElementEntry.Resource, kafka.Entry.Type);
        Assert.Equal("kafka", kafka.Entry.Id);
        Assert.Empty(kafka.Entry.Find);                                         // признаки — из встроенного каталога
        var postgres = byFqn["postgres"];                                       // scope perService: элемента нет, есть базы сервисов
        Assert.Equal(ElementEntry.Resource, postgres.Entry.Type);
        Assert.Single(postgres.Notes);

        var scoring = byFqn["scoring"];
        Assert.Equal(ElementEntry.External, scoring.Entry.Type);
        Assert.Contains(scoring.Entry.Find, f => f.By == ResourceFind.Code && f.Value == "ScoringClient");          // имя клиента → фрагмент кода
        Assert.Contains(scoring.Entry.Find, f => f.By == ResourceFind.Section && f.Value == "*scoring.local*");    // адрес → значение в конфиге
    }

    [Fact]
    public void Apply_adds_chosen_once_and_keeps_user_entries()
    {
        var result = Result();
        var state = RegistryState.Compute(result);
        var config = result.Config;
        var before = config.Elements.Count;

        var changes = new List<string>();
        var added = RegistryState.Apply(config, state.New.Where(c => c.Suggested).Select(c => c.Entry), changes);
        Assert.Equal(state.New.Count(c => c.Suggested), added);
        Assert.Equal(before + added, config.Elements.Count);
        Assert.Equal(added, changes.Count);
        Assert.DoesNotContain(config.Elements, e => e.Type == ElementEntry.Library);

        // повторно — ничего не дублируется; запись пользователя с тем же ключом не меняется
        Assert.Equal(0, RegistryState.Apply(config, state.New.Where(c => c.Suggested).Select(c => c.Entry), changes));
        var again = new ElementEntry { Type = ElementEntry.Service, Id = "other", Find = [new ResourceFind { By = ResourceFind.Project, Value = "Acme.Payments.Api" }] };
        Assert.Equal(0, RegistryState.Apply(config, [again], changes));
        Assert.Equal("payments", ElementRegistry.Find(config.Elements, "Acme.Payments.Api")!.Id);

        // после пополнения новых нет (кроме библиотек, которые не выбирали)
        var next = RegistryState.Compute(Result(config.SerializeMinimal()));
        Assert.All(next.New, c => Assert.Equal(ElementEntry.Library, c.Entry.Type));
        Assert.Equal(2, next.New.Count);
    }

    [Fact]
    public void State_round_trips_through_file()
    {
        using var dir = new TempDir();
        var state = RegistryState.Compute(Result());
        RegistryState.Save(dir.Path, state);

        var read = RegistryState.Read(dir.Path);
        Assert.NotNull(read);
        Assert.Equal(state.Entries.Select(e => e.Status), read!.Entries.Select(e => e.Status));
        Assert.Equal(state.New.Select(c => c.Fqn), read.New.Select(c => c.Fqn));
        Assert.Equal(state.New.Select(c => c.Entry.Id), read.New.Select(c => c.Entry.Id));
        Assert.Equal(state.New.Select(c => c.Suggested), read.New.Select(c => c.Suggested));
        Assert.True(File.Exists(Path.Combine(dir.Path, ".c4gen", "registry-state.json")));
    }
    [Fact]
    public void Editor_finds_entry_status_by_index_or_by_label_after_edits()
    {
        var result = Result();
        var state = RegistryState.Compute(result);
        var elements = result.Config.Elements;

        Assert.Equal(RegistryEntryState.Found, state.EntryFor(0, elements[0])!.Status);
        Assert.Equal(RegistryEntryState.Missing, state.EntryFor(1, elements[1])!.Status);   // без id — по ключу проекта

        // первую запись удалили в редакторе: номера сдвинулись, состояние находится по имени
        Assert.Equal(RegistryEntryState.Found, state.EntryFor(2, elements[3])!.Status);    // redis на месте 2
        Assert.Equal("redis", state.EntryFor(2, elements[3])!.Element);

        // новая запись, которой не было в генерации, — без статуса
        Assert.Null(state.EntryFor(5, new ElementEntry { Type = ElementEntry.Resource, Id = "kafka" }));
    }
}
