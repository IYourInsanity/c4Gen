using Tools.C4Gen.Model;

namespace Tools.C4Gen.Analysis;

/// <summary>
/// Находит интеграционные события по наследованию (IntegrationEvent, IPartitionedIntegrationEvent и всё,
/// что от них унаследовано через промежуточные классы, в любом проекте решения) и превращает
/// сырые кандидаты в факты: создание экземпляра → публикация, первый параметр Handle/Consume → обработка.
/// Так не важно, через что отправляется событие: Wolverine IMessageBus, outbox или своя обёртка.
/// </summary>
internal static class IntegrationEventResolver
{
    public static IReadOnlySet<string> Apply(IEnumerable<ProjectInfo> projects, IReadOnlyCollection<string> baseTypes)
    {
        var all = projects.ToList();
        var events = new HashSet<string>(StringComparer.Ordinal);
        if (baseTypes.Count == 0) return events;

        var bases = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var project in all)
        foreach (var (type, typeBases) in project.TypeBases)
        {
            if (!bases.TryGetValue(type, out var set)) bases[type] = set = new HashSet<string>(StringComparer.Ordinal);
            set.UnionWith(typeBases);
        }

        // Наследники базовых типов, транзитивно (до неподвижной точки).
        var roots = new HashSet<string>(baseTypes, StringComparer.Ordinal);
        bool changed;
        do
        {
            changed = false;
            foreach (var (type, typeBases) in bases)
            {
                if (events.Contains(type) || roots.Contains(type)) continue;
                if (typeBases.Any(b => roots.Contains(b) || events.Contains(b)))
                    changed |= events.Add(type);
            }
        } while (changed);

        // Промежуточные абстракции (DomainIntegrationEvent : IntegrationEvent) создаваться не будут, их оставляем —
        // но интерфейсы-маркеры, от которых кто-то наследуется, событиями не считаем.
        events.RemoveWhere(e => e.Length > 1 && e[0] == 'I' && char.IsUpper(e[1]));

        foreach (var project in all)
        {
            foreach (var (type, file, line) in project.CreatedTypes)
                // создание экземпляра — слабое доказательство публикации (может быть маппинг, тест, перекладка);
                // явный Publish/Send/outbox от сканера — сильное и перекрывает слабые (ModelBuilder.AddMessaging)
                if (events.Contains(type)) project.Facts.Add(new SourceFact(FactKind.Publishes, type, file, Extra: "weak", Line: line));
            foreach (var (type, file, line) in project.HandledTypes)
                if (events.Contains(type)) project.Facts.Add(new SourceFact(FactKind.Consumes, type, file, Line: line));

            var distinct = project.Facts.Distinct().ToList();
            project.Facts.Clear();
            project.Facts.AddRange(distinct);
        }

        return events;
    }
}
