using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Orchestration;

namespace Tools.C4Gen.Building;

/// <summary>
/// Ресурсы одного контейнера: признаки → ресурсы каталога → связи uses/db, БД сервиса, получение токенов.
/// Один код для движка v2 (ModelBuilder) и оркестратора: анализатор отдаёт только признаки (<see cref="ContainerResourceInput"/>),
/// сопоставляет с каталогом и проводит связи оркестратор.
/// </summary>
internal static class ResourceLinker
{
    /// <returns>Найденные ресурсы в порядке признаков (по ним выбирается брокер).</returns>
    public static List<Resource> Link(
        C4Element element,
        ContainerResourceInput input,
        IReadOnlyList<Resource> catalog,
        Func<Resource, C4Element> resourceElement,
        Func<Resource?, List<string>, C4Element> database,
        RelationAccumulator relations)
    {
        var hits = new List<(Resource Resource, Evidence Evidence)>();
        foreach (var s in input.Signals)
        {
            var matched = s.Kind switch
            {
                ContainerResourceInput.Package => ResourceElements.Match(catalog, package: s.Value),
                ContainerResourceInput.Type => ResourceElements.Match(catalog, type: s.Value),
                ContainerResourceInput.Section => ResourceElements.Match(catalog, section: s.Value),
                // Внешние системы по адресу соединяет AddHttp (связь http), здесь — только инфраструктура.
                ContainerResourceInput.Url => ResourceElements.MatchAddress(catalog, s.Value).Where(m => m.Resource.Kind != ResourceKind.External),
                _ => Enumerable.Empty<(Resource Resource, string How)>(),
            };
            foreach (var (r, how) in matched) hits.Add((r, new Evidence(s.File, s.Line, how)));
        }
        foreach (var h in input.RegistryHits)
            if (catalog.FirstOrDefault(r => r.Id == h.ResourceId) is { } registry)
                hits.Add((registry, new Evidence(h.File, h.Line, h.How)));
        var found = hits.Select(h => h.Resource).ToList();

        // БД сервиса: DbContext'ы + признаки баз данных.
        var dbHits = hits.Where(h => h.Resource.Kind == ResourceKind.Database).ToList();
        if (input.DbContexts.Count > 0 || dbHits.Count > 0)
        {
            var dbResource = dbHits.Select(h => h.Resource).FirstOrDefault();
            var db = database(dbResource, input.DbContexts.Select(f => f.Value).Distinct().Order(StringComparer.Ordinal).ToList());
            foreach (var f in input.DbContexts)
                relations.Add(element, db, Category.Db, f.Value, "EF Core", evidence: new Evidence(f.File, f.Line, $"DbContext {f.Value}"));
            foreach (var h in dbHits)
                relations.Add(element, db, Category.Db, h.Resource.Title, h.Resource.Technology, evidence: h.Evidence);
        }

        // Общий OIDC не нужен, если узнан конкретный IdP (Keycloak и т.п.).
        if (hits.Any(h => h.Resource.Kind == ResourceKind.Identity && h.Resource.Id != "oidc"))
            hits.RemoveAll(h => h.Resource.Id == "oidc");

        // Остальные ресурсы (кэш, поиск, хранилища, IdP, внешние); брокер — только если событий не нашлось (см. AddMessaging).
        foreach (var group in hits.Where(h => h.Resource.Kind is not (ResourceKind.Database or ResourceKind.Queue)).GroupBy(h => h.Resource.Id))
        {
            var resource = group.First().Resource;
            var target = resourceElement(resource);
            var title = resource.Kind == ResourceKind.Identity
                ? input.IsFrontend ? "вход пользователя" : "проверка токенов"
                : resource.Title;
            // внешняя система — вызов (как у адреса в AddHttp: связи сливаются), остальное — uses
            var category = resource.Kind == ResourceKind.External ? Category.Http : Category.Uses;
            foreach (var h in group)
                relations.Add(element, target, category, title, resource.Technology, evidence: h.Evidence);
        }

        // Получение токенов (client credentials) по адресу IdP из шаблона.
        foreach (var fact in input.TokenClients)
        {
            var resource = ResourceElements.Match(catalog, url: fact.Value).Select(m => m.Resource).FirstOrDefault(r => r.Kind == ResourceKind.Identity)
                           ?? catalog.First(r => r.Id == "oidc");
            relations.Add(element, resourceElement(resource), Category.Uses, "получение токена", "OAuth2 client credentials",
                evidence: new Evidence(fact.File, fact.Line, fact.Detail ?? "IdP"));
        }
        return found;
    }

    /// <summary>БД сервиса — в системе сервиса, рядом с ним (scope perService).</summary>
    public static C4Element CreateDatabase(C4Element service, Resource? resource, List<string> dbContexts)
    {
        var db = service.Parent!.AddChild(service.Id + "_db", "database", service.Title + " DB");
        db.Technology = resource?.Technology ?? resource?.Title ?? "Database";
        db.Solution = service.OwningSolution;
        if (dbContexts.Count > 0) db.Description = "DbContext: " + string.Join(", ", dbContexts);
        return db;
    }
}
