using Tools.C4Gen.Model;

namespace Tools.C4Gen.Building;

/// <summary>
/// Позволяет ссылаться на элементы в конфиге как удобно: fqn, id, заголовок или имя проекта.
/// Неоднозначные псевдонимы помечаются и не резолвятся.
/// </summary>
internal sealed class AliasIndex
{
    private readonly Dictionary<string, C4Element?> map = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string? alias, C4Element element)
    {
        if (string.IsNullOrWhiteSpace(alias)) return;
        alias = alias.Trim();
        if (map.TryGetValue(alias, out var existing))
        {
            if (existing != element) map[alias] = null;
        }
        else
        {
            map[alias] = element;
        }
    }

    public C4Element? Resolve(string? reference, C4Model model)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        reference = reference.Trim();
        return model.Find(reference) ?? (map.TryGetValue(reference, out var element) ? element : null);
    }
}
