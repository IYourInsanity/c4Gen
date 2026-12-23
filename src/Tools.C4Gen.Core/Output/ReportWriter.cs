using System.Text;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Output;

/// <summary>c4gen-report.md: что найдено и что осталось разметить руками.</summary>
public static class ReportWriter
{
    public static string Render(C4Model model, Diagnostics diag, string solutionName, int projectCount, string? environment = null)
    {
        var sb = new StringBuilder();
        var elements = model.AllElements().ToList();
        int Count(string kind) => elements.Count(e => e.Kind == kind);

        sb.Append($"# c4gen — отчёт по {solutionName}\n\n");
        sb.Append("## Сводка\n\n");
        sb.Append($"- Окружение: {environment ?? "без приоритета"}\n");
        sb.Append($"- Проектов прочитано: {projectCount}\n");
        sb.Append($"- Систем: {Count("system")}, контейнеров: {Count("container")}, компонентов: {Count("component")} " +
                  $"(из них слайсов: {elements.Count(e => e.Tags.Contains("slice"))}), общих библиотек: {Count("library")}\n");
        sb.Append($"- Фронтендов: {elements.Count(e => e.Tags.Contains("frontend"))}, шлюзов: {elements.Count(e => e.Tags.Contains("gateway"))}\n");
        sb.Append($"- Баз данных: {Count("database")}, брокеров: {Count("queue")}, кэшей: {Count("cache")}, IdP: {Count("identity")}, " +
                  $"внешних систем: {Count("external_system")} (из них создано автоматически: {elements.Count(e => e.Tags.Contains("auto"))})\n");
        foreach (var (solution, systems) in model.Solutions)
            sb.Append($"- Солюшен {solution}: {string.Join(", ", systems)}\n");
        var byKind = model.Relations.GroupBy(r => r.Kind ?? "depends").OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}");
        sb.Append($"- Связей: {model.Relations.Count} ({string.Join(", ", byKind)}); по догадке (#inferred): {model.Relations.Count(r => r.Inferred)}\n");
        if (diag.SourcesUsed.Count > 0)
            sb.Append($"- Источники: {string.Join(", ", diag.SourcesUsed.Select(s => $"{s.Key} — {s.Value}"))}\n");
        sb.Append('\n');

        sb.Append("## Требует внимания\n\n");
        var anything = false;

        if (diag.UnresolvedHttp.Count > 0)
        {
            anything = true;
            sb.Append("### HTTP-клиенты без адресата\n\n");
            sb.Append("Адрес — localhost/IP, и по имени сервис не найден. Опишите систему в реестре элементов (`type: external`, способы поиска section — адрес, code — имя клиента), " +
                      "подскажите адрес сервису в реестре элементов или выключите записью реестра (`enabled: false`).\n\n");
            sb.Append("| Контейнер | Клиент / секция | Где найдено |\n|---|---|---|\n");
            foreach (var i in diag.UnresolvedHttp.OrderBy(i => i.Container, StringComparer.Ordinal).ThenBy(i => i.Client, StringComparer.Ordinal))
                sb.Append($"| {i.Container} | `{i.Client}` | {i.Origin} ({i.Project}) |\n");
            sb.Append("\n```json\n\"resources\": [\n");
            sb.Append(string.Join(",\n", diag.UnresolvedHttp.Select(i => i.Client).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(c => $"  {{ \"id\": \"{Ids.ToId(c)}\", \"kind\": \"external\", \"match\": {{ \"routes\": [\"{c}\"] }} }}")));
            sb.Append("\n]\n```\n\n");
        }

        if (diag.Ambiguous.Count > 0)
        {
            anything = true;
            sb.Append("### Неоднозначные адресаты (связь не нарисована)\n\n");
            sb.Append("Хост/имя подходит нескольким элементам. Уточните адресом нужного сервиса в реестре элементов (`find` с `by: section`, `path: **`, `value: *адрес*`).\n\n");
            sb.Append("| Контейнер | Хост / имя | Кандидаты |\n|---|---|---|\n");
            foreach (var a in diag.Ambiguous.OrderBy(a => a.Container, StringComparer.Ordinal).ThenBy(a => a.Reference, StringComparer.Ordinal))
                sb.Append($"| {Cell(a.Container)} | `{Cell(a.Reference)}` | {Cell(a.Candidates)} |\n");
            sb.Append('\n');
        }

        anything |= Table(sb, "Пути фронтов без адресата",
            "Путь из каталога endpoints не совпал ни с маршрутом шлюза (UpstreamPath), ни с путями openapi-спек.",
            diag.UnmatchedFrontendCalls, "Фронт", "Пути");
        anything |= Table(sb, "Сообщения публикуются, но потребитель в решении не найден",
            "Это может быть внешний потребитель или опечатка в имени типа.", diag.UnconsumedMessages, "Сообщение", "Кто публикует");
        anything |= Table(sb, "Сообщения потребляются, но издатель в решении не найден",
            "Издатель — внешняя система? Опишите её в `resources` с `uses`.", diag.UnpublishedMessages, "Сообщение", "Кто потребляет");
        anything |= Table(sb, "gRPC-клиенты без сервера в решении", "", diag.UnmatchedGrpcClients, "Сервис", "Клиенты");

        if (!anything) sb.Append("Всё разрешено автоматически.\n\n");

        if (diag.AutoExternalSystems.Count > 0)
        {
            sb.Append("## Внешние системы, созданные автоматически\n\n");
            sb.Append("Переименуйте/склейте их записью реестра (`type: external`, способы поиска section — адрес, code — имя клиента) — связи станут подтверждёнными. Быстрее всего — «найдено N новых» (`c4gen elements`).\n\n");
            sb.Append("| Контейнер | Клиент / хост | → Элемент |\n|---|---|---|\n");
            foreach (var a in diag.AutoExternalSystems.OrderBy(a => a.Target, StringComparer.Ordinal).ThenBy(a => a.Container, StringComparer.Ordinal))
                sb.Append($"| {a.Container} | `{a.Client}` | `{a.Target}` |\n");
            sb.Append('\n');
        }

        if (diag.AutoResolvedHttp.Count > 0)
        {
            sb.Append("## Автоматически сопоставленные HTTP-клиенты (проверьте)\n\n");
            sb.Append("| Контейнер | Клиент | → Элемент |\n|---|---|---|\n");
            foreach (var a in diag.AutoResolvedHttp.OrderBy(a => a.Container, StringComparer.Ordinal).ThenBy(a => a.Client, StringComparer.Ordinal))
                sb.Append($"| {a.Container} | `{a.Client}` | `{a.Target}` |\n");
            sb.Append('\n');
        }

        if (diag.RenamedElements.Count > 0)
        {
            sb.Append($"## Переименованные элементы ({diag.RenamedElements.Count})\n\n");
            sb.Append(diag.RewrittenManualFiles.Count > 0
                ? $"Ссылки исправлены автоматически в: {string.Join(", ", diag.RewrittenManualFiles.Select(f => $"`{f}`"))}. "
                : "В manual/ ссылок на них не было. ");
            sb.Append("Проверьте `c4gen.json`, если там указаны fqn (имена проектов и id не меняются). Закрепить id можно свойством `<C4Id>` в csproj.\n\n");
            sb.Append("| Было | Стало |\n|---|---|\n");
            foreach (var (oldFqn, newFqn) in diag.RenamedElements.OrderBy(r => r.Old, StringComparer.Ordinal))
                sb.Append($"| `{oldFqn}` | `{newFqn}` |\n");
            sb.Append('\n');
        }

        WriteRunDetails(sb, diag);

        if (diag.GatewayRuns.Count == 0 && diag.GatewayRoutes.Count > 0)
        {
            var unresolved = diag.GatewayRoutes.Count(r => r.Target is null);
            sb.Append($"## Маршруты шлюзов ({diag.GatewayRoutes.Count}, не сопоставлено: {unresolved})\n\n");
            sb.Append("Не сопоставленный маршрут: добавьте адрес сервису в реестре элементов или опишите внешнюю систему (`type: external`).\n\n");
            sb.Append("| Шлюз | Маршрут | Путь | Кластер / ServiceName | → Сервис | Как найден | Источник |\n|---|---|---|---|---|---|---|\n");
            foreach (var r in diag.GatewayRoutes.OrderBy(r => r.Gateway, StringComparer.Ordinal).ThenBy(r => r.Target is null ? 0 : 1).ThenBy(r => r.Route, StringComparer.Ordinal))
                sb.Append($"| {Cell(r.Gateway)} | {Cell(r.Route)} | `{Cell(r.Path)}` | {Cell(r.Cluster)} | {(r.Target is null ? "**—**" : $"`{r.Target}`")} | {Cell(r.Method)} | {Cell(r.Source)} |\n");
            sb.Append('\n');
        }

        if (diag.ApiChanges.Count > 0)
        {
            sb.Append("## Изменения API с прошлого запуска\n\n");
            sb.Append("`+` добавлен, `−` удалён (ломающее изменение для клиентов), `~` изменилось описание операции. Подробности — catalog/api.md.\n\n");
            foreach (var (service, changes) in diag.ApiChanges)
            {
                sb.Append($"**{service}**\n\n");
                foreach (var change in changes) sb.Append($"- `{change}`\n");
                sb.Append('\n');
            }
        }

        if (diag.Orphans.Count > 0)
        {
            sb.Append("## Библиотеки, не входящие ни в один контейнер\n\n");
            sb.Append("Если среди них есть сервис без своего Host-проекта — укажите `elements.<проект>.kind: module` (или `<C4Kind>Module</C4Kind>` в csproj).\n\n");
            foreach (var o in diag.Orphans) sb.Append($"- {o}\n");
            sb.Append('\n');
        }

        if (diag.DeployableReferences.Count > 0)
        {
            sb.Append("## Ссылки одного запускаемого проекта на другой (в модели проигнорированы)\n\n");
            foreach (var r in diag.DeployableReferences) sb.Append($"- {r}\n");
            sb.Append('\n');
        }

        var inferred = model.Relations.Where(r => r.Inferred).OrderBy(r => r.Source, StringComparer.Ordinal).ThenBy(r => r.Target, StringComparer.Ordinal).ToList();
        if (inferred.Count > 0)
        {
            sb.Append($"## Связи по догадке ({inferred.Count})\n\n");
            sb.Append("Найдены по похожему имени или хосту (на схеме — тег #inferred). Подтвердить: адрес у сервиса или внешней системы в реестре элементов (`find` с `by: section`, `path: **`, `value: *адрес*`).\n\n");
            sb.Append("| Откуда | Куда | Вид | Основание |\n|---|---|---|---|\n");
            foreach (var r in inferred)
                sb.Append($"| `{r.Source}` | `{r.Target}` | {r.Kind} | {Cell(string.Join("; ", (r.Evidence ?? []).Take(3)))} |\n");
            sb.Append('\n');
        }

        // связи от правил проекта: первое доказательство — «.c4gen/rules/x.lua:7 — правило»
        static string? RuleOf(C4Relation r) => (r.Evidence ?? []).FirstOrDefault(e => e.EndsWith(" — правило", StringComparison.Ordinal)) is { } e
            ? e[..^" — правило".Length]
            : null;
        var fromRules = model.Relations.Select(r => (Relation: r, Rule: RuleOf(r))).Where(x => x.Rule is not null)
            .OrderBy(x => x.Rule, StringComparer.Ordinal).ThenBy(x => x.Relation.Source, StringComparer.Ordinal).ToList();
        if (fromRules.Count > 0)
        {
            sb.Append($"## Связи от правил проекта ({fromRules.Count})\n\n");
            sb.Append("Построены правилами `.c4gen/rules/**/*.lua` (или подтверждены ими). Проверка правил: `c4gen rules test`.\n\n");
            sb.Append("| Откуда | Куда | Вид | Правило |\n|---|---|---|---|\n");
            foreach (var (r, rule) in fromRules)
                sb.Append($"| `{r.Source}` | `{r.Target}` | {r.Kind} | `{Cell(rule!)}` |\n");
            sb.Append('\n');
        }

        if (diag.SharedPublishers.Count > 0)
        {
            sb.Append("## События без известного издателя\n\n");
            sb.Append("Создаются только в общей библиотеке, которую подключают несколько сервисов. Укажите издателя: `advanced.events.publishers`.\n\n");
            sb.Append("| Событие | Библиотека | Где | Кандидаты |\n|---|---|---|---|\n");
            foreach (var p in diag.SharedPublishers)
                sb.Append($"| `{Cell(p.Message)}` | {Cell(p.Library)} | {Cell(p.Evidence)} | {Cell(p.Candidates)} |\n");
            sb.Append('\n');
        }

        WriteLibraryHomes(sb, diag, value => value);

        sb.Append($"## Контейнеры ({diag.Containers.Count})\n\n");
        sb.Append("| Проект | Тип | Система | Солюшен | Элемент |\n|---|---|---|---|---|\n");
        foreach (var c in diag.Containers.OrderBy(c => c.System, StringComparer.Ordinal).ThenBy(c => c.Project, StringComparer.OrdinalIgnoreCase))
            sb.Append($"| {Cell(c.Project)} | {c.Kind} | {Cell(c.System)} | {Cell(c.Solution)} | `{c.Element}` |\n");
        sb.Append('\n');

        if (diag.Excluded.Count > 0)
        {
            sb.Append("## Исключённые запускаемые проекты\n\n");
            foreach (var (project, reason) in diag.Excluded) sb.Append($"- {project} — {reason}\n");
            sb.Append('\n');
        }

        var warnings = diag.Warnings.Distinct(StringComparer.Ordinal).ToList();
        if (warnings.Count > 0)
        {
            sb.Append("## Предупреждения\n\n");
            foreach (var w in warnings) sb.Append($"- {w}\n");
            sb.Append('\n');
        }

        return sb.ToString().Replace("\r\n", "\n");
    }

    internal static void WriteLibraryHomes(StringBuilder sb, Diagnostics diag, Func<string, string> display)
    {
        if (diag.LibraryHomes.Count == 0) return;
        string Label(string? value) => value is null ? "—" : Cell(display(value));
        sb.Append("## Связи общих библиотек\n\n");
        sb.Append("Показаны библиотеки нескольких сервисов и библиотеки одного сервиса с фактами связей. Учитываются транзитивные ссылки.\n\n");
        sb.Append("Числа показывают факты до поиска адресатов. Получатель использует факты при построении модели, но связь может не появиться. ");
        sb.Append("Без хозяина эти факты не передаются. Пакеты, типы и адреса по-прежнему могут указывать на ресурсы потребителей.\n\n");
        sb.Append("| Библиотека | Подключают | Хозяин | Причина | Получатель фактов | gRPC | HTTP | Сообщения | DbContext |\n");
        sb.Append("|---|---|---|---|---|---:|---:|---:|---:|\n");
        foreach (var h in diag.LibraryHomes.OrderBy(h => h.Library, StringComparer.Ordinal))
        {
            var reason = h.Reason switch
            {
                LibraryHomeReason.Owner => "owner",
                LibraryHomeReason.Single => "единственный потребитель",
                LibraryHomeReason.Name => "имя",
                LibraryHomeReason.Folder => "папка",
                _ => "хозяин не найден",
            };
            var f = h.Facts;
            var recipient = f.Total == 0 ? "нет фактов" : h.FactRecipient is null ? "никому" : Label(h.FactRecipient);
            sb.Append($"| {Label(h.Library)} | {Label(h.UsedBy)} | {Label(h.Home)} | {reason} | {recipient} | {f.GrpcClients} | {f.HttpClients} | {f.Messages} | {f.DbContexts} |\n");
        }
        sb.Append('\n');
    }

    private static void WriteRunDetails(StringBuilder sb, Diagnostics diag)
    {
        if (diag.SourceRuns.Count > 0)
        {
            sb.Append("## Что нашли источники\n\n");
            foreach (var source in diag.SourceRuns)
            {
                var cause = source.Nothing switch
                {
                    "mask" => "нет совпадений по маске", "disabled" => "источник или анализатор выключен",
                    "excluded" => "всё исключено", "no-deployable" => "нет запускаемых приложений",
                    "analyzer-error" => "анализатор не вернул результат", _ => null,
                };
                var index = source.Index < 0 ? "" : $"sources[{source.Index}] · ";
                sb.Append($"### {index}{source.Analyzer} · `{Cell(source.Path)}`\n\n");
                sb.Append($"Входов: {source.Files}, единиц: {source.Units}, контейнеров: {source.Containers}, библиотек: {source.Libraries}, исключено: {source.Excluded}.");
                if (cause is not null) sb.Append($" **{cause}** (`{source.Nothing}`).");
                sb.Append("\n\n");
                foreach (var unit in source.UnitsList)
                {
                    var outcome = unit.Kind switch
                    {
                        "container" => unit.Element,
                        "library" => "библиотека" + (unit.Element is null ? "" : $" в {unit.Element}"),
                        "excluded" => unit.Reason, _ => "без контейнера",
                    };
                    sb.Append($"- `{Cell(unit.Name)}` ({Cell(unit.Path)}) → {Cell(outcome)}\n");
                }
                sb.Append('\n');
            }
        }
        if (diag.FindReport.Count > 0)
        {
            sb.Append("## Реестр: какие способы сработали\n\n| Запись | Найти по | Мест | Где |\n|---|---|---:|---|\n");
            foreach (var (label, method, places) in diag.FindReport)
                sb.Append($"| `{Cell(label)}` | `{Cell(method)}` | {places.Length} | {(places.Length == 0 ? "—" : string.Join("<br>", places.Select(p => Cell(p))))} |\n");
            sb.Append('\n');
        }
        if (diag.GatewayRuns.Count == 0) return;
        sb.Append("## Шлюзы: что прочитано и куда ведут маршруты\n\n");
        foreach (var gateway in diag.GatewayRuns)
        {
            sb.Append($"### {gateway.Gateway}\n\nФайлов: {gateway.Files.Count}, маршрутов из кода: {gateway.CodeRoutes}, всего маршрутов: {gateway.Routes.Count}.\n\n");
            foreach (var f in gateway.Files)
                sb.Append($"- `{Cell(f.File)}` · {Cell(f.Section ?? "—")} · маршрутов {f.Routes}, кластеров {f.Clusters}{(f.Note is null ? "" : " · " + f.Note)}\n");
            sb.Append('\n');
            if (gateway.Routes.Count == 0) continue;
            if (gateway.Routes.Any(r => r.Target is null))
                sb.Append("Для маршрутов без цели проверьте адрес сервиса и записи внешних систем в реестре.\n\n");
            sb.Append("| Маршрут | Путь | Кластер / ServiceName | Цель | Способ | Адрес | Источник |\n|---|---|---|---|---|---|---|\n");
            foreach (var r in gateway.Routes.OrderBy(r => r.Target is null ? 0 : 1).ThenBy(r => r.Route, StringComparer.Ordinal))
            {
                var detail = r.Detail;
                var how = detail is null ? r.How : $"{r.How} · {detail.Method}";
                sb.Append($"| {Cell(r.Route)} | `{Cell(detail?.Path ?? r.Prefix)}` | {Cell(detail?.Cluster)} | {Cell(r.Target ?? "нет цели")} | {Cell(how)} | {Cell(r.Address ?? "—")} | {Cell(detail?.Source ?? "OpenAPI")} |\n");
            }
            sb.Append('\n');
        }
    }

    private static bool Table(StringBuilder sb, string title, string hint,
        SortedDictionary<string, SortedSet<string>> data, string keyHeader, string valueHeader)
    {
        if (data.Count == 0) return false;
        sb.Append($"### {title}\n\n");
        if (hint.Length > 0) sb.Append(hint).Append("\n\n");
        sb.Append($"| {keyHeader} | {valueHeader} |\n|---|---|\n");
        foreach (var (key, values) in data) sb.Append($"| `{key}` | {string.Join(", ", values)} |\n");
        sb.Append('\n');
        return true;
    }

    private static string Cell(string? value) =>
        (value ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

    public static void PrintSummary(C4Model model, Diagnostics diag)
    {
        var elements = model.AllElements().ToList();
        Console.WriteLine(
            $"Модель:    систем {elements.Count(e => e.Kind == "system")}, контейнеров {elements.Count(e => e.Kind == "container")}, " +
            $"компонентов {elements.Count(e => e.Kind == "component")}, связей {model.Relations.Count}");

        if (diag.GatewayRoutes.Count > 0)
            Console.WriteLine($"Шлюзы:     маршрутов {diag.GatewayRoutes.Count}, не сопоставлено {diag.GatewayRoutes.Count(r => r.Target is null)}");
        var todo = diag.UnresolvedHttp.Count + diag.UnconsumedMessages.Count + diag.UnpublishedMessages.Count + diag.UnmatchedGrpcClients.Count
                   + diag.Ambiguous.Count + diag.UnmatchedFrontendCalls.Count;
        if (todo > 0) Console.WriteLine($"Внимание:  {todo} пунктов требуют разметки — см. c4gen-report.md");
        var warnings = diag.Warnings.Distinct(StringComparer.Ordinal).Count();
        if (warnings > 0) Console.WriteLine($"Предупреждений: {warnings} — см. c4gen-report.md");
    }
}
