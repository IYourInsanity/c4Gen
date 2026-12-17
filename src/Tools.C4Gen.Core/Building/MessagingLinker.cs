using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Building;

/// <summary>Сервис для сопоставления сообщений: контейнер, проект, фреймворк (Wolverine/MassTransit) и брокер из ресурсов.</summary>
internal sealed class MessagingService(C4Element element, string project, string projectPath, string? framework, Resource? broker)
{
    public C4Element Element { get; } = element;
    public string Project { get; } = project;
    public string ProjectPath { get; } = projectPath;
    public string? Framework { get; } = framework;
    public Resource? Broker { get; } = broker;
    public bool HasMessaging => Framework is not null || Broker is not null;
    public bool HasAsyncRelations { get; set; }
}

/// <summary>
/// События и запросы: издатели ↔ подписчики по имени сообщения, брокер, «потребитель/издатель вне решения».
/// Один код для движка v2 и оркестратора: анализатор отдаёт точки публикации/обработки (<see cref="MessagingInput"/>),
/// сопоставляет и проводит связи оркестратор — по своему конфигу (advanced.events.publishers, crossServiceDetail).
/// </summary>
internal static class MessagingLinker
{
    private sealed record Endpoint(MessagingService Svc, C4Element Element, string Message, bool Request, string File, int Line, string? Extra);

    /// <returns>Сообщения, у которых есть издатель (после правок из конфига).</returns>
    public static HashSet<string> Link(
        MessagingInput input,
        IReadOnlyList<MessagingService> services,
        Func<string, C4Element?> resolve,
        C4GenConfig config,
        Func<Resource, C4Element> resourceElement,
        RelationAccumulator relations,
        Diagnostics diag,
        Action<string> warn)
    {
        var containerLevel = config.Advanced.CrossServiceDetail != "component";
        var byElement = services.ToDictionary(s => s.Element.Fqn, StringComparer.Ordinal);
        var publishers = new List<Endpoint>();
        var consumers = new List<Endpoint>();
        foreach (var e in input.Endpoints)
        {
            if (resolve(e.Container) is not { } container || !byElement.TryGetValue(container.Fqn, out var svc) || resolve(e.Element) is not { } element)
                continue;
            var endpoint = new Endpoint(svc, element, e.Message, e.Kind == MessagingEndpoint.Request, e.File, e.Line, e.Extra);
            (e.Kind == MessagingEndpoint.Consume ? consumers : publishers).Add(endpoint);
        }
        var topics = input.Topics.ToDictionary(t => t.Key, t => new SortedSet<string>(t.Value, StringComparer.Ordinal), StringComparer.Ordinal);

        // Явная публикация (Publish/Send/outbox) перекрывает «создал экземпляр» в других местах.
        var strong = publishers.Where(p => p.Extra != "weak").Select(p => p.Message).ToHashSet(StringComparer.Ordinal);
        publishers.RemoveAll(p => p.Extra == "weak" && strong.Contains(p.Message));

        // advanced.events.publishers — издатели, указанные руками.
        foreach (var (message, owners) in config.Advanced.Events.Publishers)
        {
            publishers.RemoveAll(p => p.Message == message);
            foreach (var owner in owners)
            {
                var svc = services.FirstOrDefault(c => c.Project.Equals(owner, StringComparison.OrdinalIgnoreCase)
                                                       || c.Element.Id.Equals(owner, StringComparison.OrdinalIgnoreCase)
                                                       || c.Element.Title.Equals(owner, StringComparison.OrdinalIgnoreCase));
                if (svc is null)
                {
                    warn($"advanced.events.publishers[{message}]: сервис '{owner}' не найден.");
                    continue;
                }
                publishers.Add(new Endpoint(svc, svc.Element, message, false, "c4gen.json", 0, "config"));
            }
        }
        var known = publishers.Select(p => p.Message).ToHashSet(StringComparer.Ordinal);

        var consumersByMessage = consumers.GroupBy(c => c.Message).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var publishedMessages = publishers.Select(p => p.Message).ToHashSet(StringComparer.Ordinal);

        string Detail(string label, string message) =>
            topics.TryGetValue(message, out var t) ? $"{label} (topic: {string.Join(", ", t)})" : label;
        static string Technology(MessagingService s) =>
            s.Broker is null ? s.Framework ?? "async"
            : s.Framework is null ? s.Broker.Title : $"{s.Broker.Title} ({s.Framework})";

        foreach (var pub in publishers)
        {
            var label = pub.Request ? $"request {pub.Message}" : pub.Message;
            if (consumersByMessage.TryGetValue(pub.Message, out var targets))
            {
                foreach (var sub in targets.Where(t => t.Svc != pub.Svc || !containerLevel))
                {
                    relations.Add(pub.Element, sub.Element, Category.Messages, label, Technology(pub.Svc), Detail(label, pub.Message),
                        new Evidence(pub.File, pub.Line, $"публикует {pub.Message}"));
                    relations.Add(pub.Element, sub.Element, Category.Messages, label, null, null,
                        new Evidence(sub.File, sub.Line, $"обрабатывает {pub.Message}"));
                    pub.Svc.HasAsyncRelations = true;
                    sub.Svc.HasAsyncRelations = true;
                }
            }
            else if (pub.Svc.HasMessaging)
            {
                Diagnostics.AddTo(diag.UnconsumedMessages, pub.Message, pub.Svc.Element.Title);
                if (pub.Svc.Broker is not null)
                    relations.Add(pub.Element, resourceElement(pub.Svc.Broker), Category.Messages, label, Technology(pub.Svc), Detail(label, pub.Message),
                        new Evidence(pub.File, pub.Line, $"публикует {pub.Message} (потребитель вне решения)"));
            }
        }

        foreach (var sub in consumers.Where(c => !publishedMessages.Contains(c.Message)))
        {
            Diagnostics.AddTo(diag.UnpublishedMessages, sub.Message, sub.Svc.Element.Title);
            if (sub.Svc.Broker is not null)
                relations.Add(resourceElement(sub.Svc.Broker), sub.Element, Category.Messages, sub.Message, Technology(sub.Svc), Detail(sub.Message, sub.Message),
                    new Evidence(sub.File, sub.Line, $"обрабатывает {sub.Message} (издатель вне решения)"));
        }

        // Брокер есть, но событий не нашлось — показываем зависимость от брокера, чтобы он не пропал со схемы.
        foreach (var s in services.Where(c => c.Broker is not null && !c.HasAsyncRelations))
            relations.Add(s.Element, resourceElement(s.Broker!), Category.Uses, s.Broker!.Title, Technology(s),
                evidence: new Evidence(s.ProjectPath, 0, "пакет брокера"));

        return known;
    }
}
