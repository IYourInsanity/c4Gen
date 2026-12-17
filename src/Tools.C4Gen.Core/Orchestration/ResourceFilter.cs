using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Orchestration;

/// <summary>
/// Выключенные ресурсы (записи реестра ресурсов с enabled: false): узнаются как обычно — поэтому их адреса не превращаются в
/// «неизвестные внешние системы», — но перед записью модели убираются вместе со связями. Замена «Исключений».
/// </summary>
public static class ResourceFilter
{
    /// <returns>Сколько элементов убрано.</returns>
    public static int RemoveDisabled(C4Model model, C4GenConfig config)
    {
        var disabled = config.ResourceConfigs().Where(r => !r.Enabled && !string.IsNullOrWhiteSpace(r.Id))
            .Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (disabled.Count == 0) return 0;

        var doomed = model.AllElements()
            .Where(e => model.ResourceIds.TryGetValue(e.Fqn, out var id) && disabled.Contains(id)
                        || model.DatabaseResources.TryGetValue(e.Fqn, out var db) && disabled.Contains(db))
            .ToList();
        if (doomed.Count == 0) return 0;

        var fqns = doomed.SelectMany(e => e.DescendantsAndSelf()).Select(e => e.Fqn).ToHashSet(StringComparer.Ordinal);
        foreach (var element in doomed)
        {
            if (element.Parent is { } parent) parent.Children.Remove(element);
            else model.Roots.Remove(element);
        }
        model.Relations.RemoveAll(r => fqns.Contains(r.Source) || fqns.Contains(r.Target));
        foreach (var fqn in fqns)
        {
            model.ResourceIds.Remove(fqn);
            model.DatabaseResources.Remove(fqn);
        }
        return doomed.Count;
    }
}
