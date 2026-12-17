using Tools.C4Gen.Model;

namespace Tools.C4Gen.Analysis;

/// <summary>
/// Запросы и уведомления медиатора (MediatR и похожие: IRequest, IRequest&lt;T&gt;, INotification, IStreamRequest&lt;T&gt;)
/// обрабатываются внутри процесса — это не сообщения между сервисами. Их Send/Publish и обработчики
/// убираются из фактов событий по наследованию типов во всём решении (команда объявлена в одном проекте,
/// отправляется из другого).
/// </summary>
internal static class InProcessMessages
{
    /// <summary>Маркеры внутрипроцессных сообщений (имена без generic-аргументов).</summary>
    public static readonly IReadOnlySet<string> Markers = new HashSet<string>(StringComparer.Ordinal)
    {
        "IRequest", "IBaseRequest", "INotification", "IStreamRequest",
    };

    /// <returns>Найденные внутрипроцессные типы (для тестов и диагностики).</returns>
    public static IReadOnlySet<string> Apply(IEnumerable<ProjectInfo> projects)
    {
        var all = projects.ToList();
        var bases = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var project in all)
        foreach (var (type, typeBases) in project.TypeBases)
        {
            if (!bases.TryGetValue(type, out var set)) bases[type] = set = new HashSet<string>(StringComparer.Ordinal);
            set.UnionWith(typeBases);
        }

        var found = new HashSet<string>(StringComparer.Ordinal);
        bool changed;
        do
        {
            changed = false;
            foreach (var (type, typeBases) in bases)
            {
                if (found.Contains(type) || Markers.Contains(type)) continue;
                if (typeBases.Any(b => Markers.Contains(b) || found.Contains(b)))
                    changed |= found.Add(type);
            }
        } while (changed);

        if (found.Count == 0) return found;
        foreach (var project in all)
            project.Facts.RemoveAll(f => f.Kind is FactKind.Publishes or FactKind.Consumes or FactKind.Requests && found.Contains(f.Value));
        return found;
    }
}
