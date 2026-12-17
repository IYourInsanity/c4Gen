using Tools.C4Gen.Config;

namespace Tools.C4Gen.Engine;

/// <summary>Состояние строки реестра для таблицы: точка-статус по последней генерации (0.7.16).</summary>
public enum RegistryRowState
{
    /// <summary>Генерации не было (или запись выключили и включили после неё) — точки нет.</summary>
    None,
    Found,
    Missing,
    Disabled,
    /// <summary>Записи не было в последней генерации.</summary>
    New,
}

/// <summary>Сработал ли способ поиска записи (строка «Найти по» в карточке).</summary>
public enum FindHitState
{
    /// <summary>Нет точных данных для текущего способа или запись не проверялась.</summary>
    Unknown,
    Hit,
    Miss,
}

public sealed record FindHit(FindHitState State, string Text);

/// <summary>
/// Как запись реестра показывается в таблице Desktop: тип (шлюз — «gateway», подтип service), фильтр по типу, «Найти по»
/// одной строкой, статус-точка и «сработал ли» у способа. Формат c4gen.json не меняется: шлюз — service с role gateway.
/// </summary>
public static class RegistryRows
{
    public const string Gateway = "gateway";

    /// <summary>Варианты фильтра по типу: типы реестра и gateway после service.</summary>
    public static readonly IReadOnlyList<string> FilterTypes =
        [ElementEntry.Service, Gateway, ElementEntry.Frontend, ElementEntry.Library, ElementEntry.Resource, ElementEntry.External];

    public static bool IsGateway(ElementEntry e) =>
        string.Equals(e.Type, ElementEntry.Service, StringComparison.OrdinalIgnoreCase)
        && string.Equals(e.Role, Gateway, StringComparison.OrdinalIgnoreCase);

    /// <summary>Тип в колонке: «gateway» у шлюза, иначе type записи.</summary>
    public static string? DisplayType(ElementEntry e) => IsGateway(e) ? Gateway : e.Type;

    /// <summary>Фильтр по типу: gateway — только шлюзы, service — все сервисы вместе со шлюзами (подтип).</summary>
    public static bool MatchesType(ElementEntry e, string filter) =>
        string.Equals(filter, Gateway, StringComparison.OrdinalIgnoreCase)
            ? IsGateway(e)
            : string.Equals(e.Type, filter, StringComparison.OrdinalIgnoreCase);

    /// <summary>Новая запись при фильтре: gateway → service с role gateway, остальное — тип как есть.</summary>
    public static void ApplyType(ElementEntry e, string filter)
    {
        if (string.Equals(filter, Gateway, StringComparison.OrdinalIgnoreCase))
        {
            e.Type = ElementEntry.Service;
            e.Role = Gateway;
        }
        else e.Type = filter;
    }

    /// <summary>Подпись для отчёта и CLI без значений секретных путей.</summary>
    public static string ForReport(ResourceFind f) =>
        f.By == ResourceFind.Section && SecretPaths.WarningFor(f) is not null
            ? $"секция {f.Path} = {SecretPaths.Mask}" : Short(f);

    public static string Short(ResourceFind f)
    {
        var kind = f.By switch
        {
            ResourceFind.Project => "проект",
            ResourceFind.Package => "пакет",
            ResourceFind.Code => "код",
            ResourceFind.Section => "секция",
            _ => f.By,
        };
        var text = f.By == ResourceFind.Section ? (f.Path ?? "") + (f.Value.Length > 0 ? " = " + f.Value : "") : f.Value;
        return kind + " " + text + (f.Deep && f.By is ResourceFind.Code or ResourceFind.Package ? " (в глубине)" : "");
    }

    /// <summary>
    /// «Найти по» одной строкой: способы через « · »; без способов — чем запись находится без них: ресурс каталога —
    /// встроенными признаками, остальное — по id.
    /// </summary>
    public static string FindText(ElementEntry e)
    {
        var finds = e.Find.Where(f => f is not null && !f.IsEmpty).ToList();
        if (finds.Count > 0) return string.Join(" · ", finds.Select(Short));
        if (e.Id is not { Length: > 0 } id) return "";
        if (ElementRegistry.IsResource(e))
            return ResourceCatalog.Defaults.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
                ? "— встроенные признаки " + id
                : "— способов нет";
        return "— по id " + id;
    }

    /// <summary>Статус строки: выключена — всегда «выключена»; без генерации — нет; записи не было в генерации — новая.</summary>
    public static RegistryRowState RowState(ElementEntry e, int index, RegistryState? state)
    {
        if (!e.Enabled) return RegistryRowState.Disabled;
        if (state is null) return RegistryRowState.None;
        return state.EntryFor(index, e)?.Status switch
        {
            RegistryEntryState.Found => RegistryRowState.Found,
            RegistryEntryState.Missing => RegistryRowState.Missing,
            // была выключена в генерации, сейчас включена — покажет следующая генерация
            RegistryEntryState.Disabled => RegistryRowState.None,
            _ => RegistryRowState.New,
        };
    }

    /// <summary>Текст статуса: для поиска по таблице и подсказки у точки.</summary>
    public static string RowText(RegistryRowState s) => s switch
    {
        RegistryRowState.Found => "найден",
        RegistryRowState.Missing => "не найден",
        RegistryRowState.Disabled => "выключен",
        RegistryRowState.New => "новая запись",
        _ => "",
    };

    /// <summary>
    /// Точные попадания по ключу и области поиска. Для старого файла — оценка по статусу записи:
    /// не найдена — не сработал ни один; найдена — сработал, если способ, которым она находится, единственный
    /// (у сервиса, фронта и библиотеки находят способы «проект», секция у сервиса — адрес для входящих вызовов;
    /// у ресурса и внешней системы свои способы заменяют встроенные признаки); иначе — неизвестно.
    /// </summary>
    public static FindHit HitOf(ElementEntry e, int findIndex, RegistryRowState row, IReadOnlyList<RegistryFindHit>? hits = null)
    {
        if (findIndex < 0 || findIndex >= e.Find.Count || e.Find[findIndex] is not { } find)
            return new(FindHitState.Unknown, "");
        if (hits is not null && row is (RegistryRowState.Found or RegistryRowState.Missing))
        {
            var hit = hits.FirstOrDefault(h => h.Key == find.Key && h.Deep == find.Deep);
            if (hit is null) return new(FindHitState.Unknown, "способ изменён после генерации");
            return hit.Count == 0 ? new(FindHitState.Miss, "ничего не нашло")
                : new(FindHitState.Hit, $"Сработало: {hit.Where}" + (hit.Count > 1 ? $" · ещё {hit.Count - 1}" : ""));
        }
        switch (row)
        {
            case RegistryRowState.Missing:
                return new(FindHitState.Miss, "не сработал: запись не найдена в последней генерации");
            case RegistryRowState.Disabled:
                return new(FindHitState.Unknown, "запись выключена — способы не проверялись");
            case RegistryRowState.New:
                return new(FindHitState.Unknown, "запись новая — покажет следующая генерация");
            case RegistryRowState.None:
                return new(FindHitState.Unknown, "генерации ещё не было");
        }

        var binding = ElementRegistry.IsResource(e)
            ? e.Find.Where(f => f is not null && !f.IsEmpty).ToList()
            : e.Find.Where(f => f is not null && !f.IsEmpty && f.By == ResourceFind.Project).ToList();
        if (!binding.Contains(find))
            return new(FindHitState.Unknown, find.By == ResourceFind.Section
                ? "адрес сервиса: нет точных данных, повторите генерацию"
                : "нет точных данных, повторите генерацию");
        if (binding.Count == 1) return new(FindHitState.Hit, "сработал: запись найдена только этим способом");
        return new(FindHitState.Unknown, $"запись найдена одним из {binding.Count} способов — для уточнения повторите генерацию");
    }
}
