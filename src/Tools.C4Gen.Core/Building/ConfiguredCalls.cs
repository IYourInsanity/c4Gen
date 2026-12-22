using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Building;

/// <summary>
/// Ручные связи сервиса и фронта из реестра (elements[].calls, v74). Связь, которую анализ уже нашёл между той же парой
/// элементов, не дублируется: из записи берётся только подпись. Иначе — новая связь вида http с подписью записи
/// (пусто — «вызывает»). Общая часть для .NET (ModelBuilder) и других анализаторов (NativeImporter).
/// </summary>
internal static class ConfiguredCalls
{
    public const string DefaultTitle = "вызывает";
    public const string Kind = "http";
    public const string Source = "c4gen.json";

    public static string Title(ElementLink link) => string.IsNullOrWhiteSpace(link.Title) ? DefaultTitle : link.Title.Trim();

    /// <summary>Предупреждение о цели, которой нет в модели (его же снимает NativeImporter, если цель нашлась у другого анализатора).</summary>
    public static string NotFound(ElementConfig element, string reference) => $"elements[{element.Key}].calls: '{reference}' не найден.";

    public static void Apply(List<C4Relation> relations, C4Element from, C4Element to, ElementLink link)
    {
        if (!RelationAccumulator.IsValid(from, to)) return;
        var found = false;
        for (var i = 0; i < relations.Count; i++)
        {
            var r = relations[i];
            if (!string.Equals(r.Source, from.Fqn, StringComparison.Ordinal) || !string.Equals(r.Target, to.Fqn, StringComparison.Ordinal)) continue;
            found = true;
            if (string.IsNullOrWhiteSpace(link.Title)) continue;
            relations[i] = r with
            {
                Title = link.Title.Trim(),
                Evidence = (r.Evidence ?? []).Append(Source).Distinct(StringComparer.Ordinal).ToList(),
            };
        }
        if (!found) relations.Add(new C4Relation(from.Fqn, to.Fqn, Title(link), Kind: Kind, Evidence: [Source]));
    }
}
