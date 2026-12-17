using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Tests;

/// <summary>Таблица реестра (0.7.16): тип шлюза, фильтр, «Найти по» строкой, статус-точка и «сработал ли» у способа.</summary>
public class RegistryRowsTests
{
    private static ResourceFind Project(string value) => new() { By = ResourceFind.Project, Value = value };
    private static ResourceFind Section(string path, string value = "") => new() { By = ResourceFind.Section, Path = path, Value = value };

    [Fact]
    public void Gateway_is_shown_as_a_type_and_filtered_as_a_subtype_of_service()
    {
        var gw = new ElementEntry { Type = ElementEntry.Service, Role = "gateway", Id = "internal_gw" };
        var service = new ElementEntry { Type = ElementEntry.Service, Id = "payments" };
        var module = new ElementEntry { Type = ElementEntry.Service, Role = "module", Id = "history" };

        Assert.Equal("gateway", RegistryRows.DisplayType(gw));
        Assert.Equal("service", RegistryRows.DisplayType(service));
        Assert.Equal("service", RegistryRows.DisplayType(module));

        Assert.True(RegistryRows.MatchesType(gw, "gateway"));
        Assert.False(RegistryRows.MatchesType(service, "gateway"));
        Assert.True(RegistryRows.MatchesType(gw, "service"));       // шлюз — тоже сервис
        Assert.True(RegistryRows.MatchesType(service, "service"));
        Assert.False(RegistryRows.MatchesType(gw, "resource"));

        var added = new ElementEntry();
        RegistryRows.ApplyType(added, "gateway");                   // формат не меняется: service + role gateway
        Assert.Equal(ElementEntry.Service, added.Type);
        Assert.Equal("gateway", added.Role);

        Assert.Equal(new[] { "service", "gateway", "frontend", "library", "resource", "external" }, RegistryRows.FilterTypes.ToArray());
    }

    [Fact]
    public void Find_text_is_one_line_of_short_ways()
    {
        var payments = new ElementEntry
        {
            Type = ElementEntry.Service, Id = "payments",
            Find = [Project("Acme.Payments.Api"), Section("**", "*payments-api*")],
        };
        Assert.Equal("проект Acme.Payments.Api · секция ** = *payments-api*", RegistryRows.FindText(payments));

        var code = new ElementEntry { Type = ElementEntry.External, Id = "scoring", Find = [new ResourceFind { By = ResourceFind.Code, Value = "IScoringClient", Deep = true }] };
        Assert.Equal("код IScoringClient (в глубине)", RegistryRows.FindText(code));

        Assert.Equal("— встроенные признаки kafka", RegistryRows.FindText(new ElementEntry { Type = ElementEntry.Resource, Id = "kafka" }));
        Assert.Equal("— способов нет", RegistryRows.FindText(new ElementEntry { Type = ElementEntry.Resource, Id = "my_store" }));
        Assert.Equal("— по id portal", RegistryRows.FindText(new ElementEntry { Type = ElementEntry.Frontend, Id = "portal" }));
    }

    [Fact]
    public void Row_state_comes_from_the_last_generation()
    {
        var entries = new List<ElementEntry>
        {
            new() { Type = ElementEntry.Service, Id = "payments", Find = [Project("Acme.Payments.Api")] },
            new() { Type = ElementEntry.Service, Id = "gone", Find = [Project("Acme.Gone.Api")] },
            new() { Type = ElementEntry.Service, Id = "seeder", Enabled = false },
            new() { Type = ElementEntry.Resource, Id = "redis" },
        };
        var state = new RegistryState
        {
            Entries =
            [
                new RegistryEntryState { Index = 0, Label = "payments", Status = RegistryEntryState.Found },
                new RegistryEntryState { Index = 1, Label = "gone", Status = RegistryEntryState.Missing },
                new RegistryEntryState { Index = 2, Label = "seeder", Status = RegistryEntryState.Disabled },
            ],
        };

        Assert.Equal(RegistryRowState.Found, RegistryRows.RowState(entries[0], 0, state));
        Assert.Equal(RegistryRowState.Missing, RegistryRows.RowState(entries[1], 1, state));
        Assert.Equal(RegistryRowState.Disabled, RegistryRows.RowState(entries[2], 2, state));
        Assert.Equal(RegistryRowState.New, RegistryRows.RowState(entries[3], 3, state));       // не было в генерации
        Assert.Equal(RegistryRowState.None, RegistryRows.RowState(entries[0], 0, null));       // генерации не было
        Assert.Equal(RegistryRowState.Disabled, RegistryRows.RowState(entries[2], 2, null));   // выключена — видно и без генерации

        // выключена в генерации, а сейчас включена — точки нет до следующей генерации
        var enabledAgain = new ElementEntry { Type = ElementEntry.Service, Id = "seeder" };
        Assert.Equal(RegistryRowState.None, RegistryRows.RowState(enabledAgain, 2, state));
        Assert.Equal("не найден", RegistryRows.RowText(RegistryRowState.Missing));
    }

    [Fact]
    public void Find_hit_is_known_only_when_the_entry_status_decides_it()
    {
        var single = new ElementEntry { Type = ElementEntry.Service, Id = "history", Find = [Project("Acme.History.Api")] };
        Assert.Equal(FindHitState.Hit, RegistryRows.HitOf(single, 0, RegistryRowState.Found).State);
        Assert.Equal(FindHitState.Miss, RegistryRows.HitOf(single, 0, RegistryRowState.Missing).State);
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(single, 0, RegistryRowState.New).State);
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(single, 0, RegistryRowState.Disabled).State);
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(single, 0, RegistryRowState.None).State);

        // у сервиса находит проект; секция — адрес для входящих вызовов, о ней статус записи ничего не говорит
        var payments = new ElementEntry
        {
            Type = ElementEntry.Service, Id = "payments",
            Find = [Project("Acme.Payments.Api"), Section("**", "*payments-api*")],
        };
        Assert.Equal(FindHitState.Hit, RegistryRows.HitOf(payments, 0, RegistryRowState.Found).State);
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(payments, 1, RegistryRowState.Found).State);
        Assert.Equal(FindHitState.Miss, RegistryRows.HitOf(payments, 1, RegistryRowState.Missing).State);

        // два проекта — каким нашлась, скажет только 0.7.8
        var two = new ElementEntry { Type = ElementEntry.Service, Id = "two", Find = [Project("A.Api"), Project("B.Api")] };
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(two, 0, RegistryRowState.Found).State);

        // ресурс: свои способы заменяют встроенные признаки — единственный способ сработал
        var redis = new ElementEntry { Type = ElementEntry.Resource, Id = "redis", Find = [Section("Redis:*", "cache-*:6379")] };
        Assert.Equal(FindHitState.Hit, RegistryRows.HitOf(redis, 0, RegistryRowState.Found).State);
        var scoring = new ElementEntry
        {
            Type = ElementEntry.External, Id = "scoring",
            Find = [Section("**", "*scoring*"), new ResourceFind { By = ResourceFind.Code, Value = "IScoringClient" }],
        };
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(scoring, 0, RegistryRowState.Found).State);

        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(single, 5, RegistryRowState.Found).State);   // нет такого способа
    }
}
