using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Tools.C4Gen.Config;

namespace Tools.C4Gen.Desktop.Editor;

/// <summary>Куда в окне ведёт место проверки ссылок: раздел «Настроек» и запись (ключ как у <see cref="ConfigDiff.KeyOf(object, int)"/>).</summary>
public sealed record LinkTarget(string? Section, string? Key);

/// <summary>
/// Места проверки ссылок (0.7.7), разложенные по объектам конфига: путь «elements[3].calls[0].to» → объект ElementLink и поле To.
/// Так ошибка попадает на своё поле формы, а не в общий список; узлы редактора ищут свои места по объекту и имени свойства.
/// </summary>
public sealed class LinkMarks
{
    private static readonly Regex Token = new(@"\.(?<name>[A-Za-z_]\w*)|\[(?<index>\d+)\]", RegexOptions.Compiled);

    private readonly Dictionary<object, Dictionary<string, List<ConfigProblem>>> byField = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, List<ConfigProblem>> byObject = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ConfigProblem, LinkTarget> targets = [];

    public static LinkMarks Empty { get; } = new();

    public static LinkMarks Build(C4GenConfig config, IEnumerable<ConfigProblem> problems)
    {
        var marks = new LinkMarks();
        foreach (var problem in problems) marks.Add(config, problem);
        return marks;
    }

    private void Add(C4GenConfig config, ConfigProblem problem)
    {
        var path = problem.Path.StartsWith("$", StringComparison.Ordinal) ? problem.Path[1..] : problem.Path;
        object? current = config;
        string? lastName = null;
        object? owner = null;
        object? record = null;
        string? section = null;
        string? key = null;
        var matches = Token.Matches(path);
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            if (match.Groups["name"].Success)
            {
                if (current is null) return;
                var property = Find(current.GetType(), match.Groups["name"].Value);
                if (property is null) return;
                owner = current;
                lastName = property.Name;
                if (i == 0) section = ConfigPlaces.Of(property) is { Page: ConfigPlace.Settings } place ? place.Section : null;
                current = i == matches.Count - 1 ? null : property.GetValue(current);
            }
            else
            {
                if (current is not IList list || !int.TryParse(match.Groups["index"].Value, out var index) || index >= list.Count) return;
                current = list[index];
                // запись первого уровня (элемент реестра, актор, источник, система) — к ней ведёт «Перейти»
                if (i == 1 && current is not null)
                {
                    record = current;
                    key = ConfigDiff.KeyOf(current, index);
                }
            }
        }
        if (owner is null || lastName is null) return;
        if (!byField.TryGetValue(owner, out var fields)) byField[owner] = fields = new Dictionary<string, List<ConfigProblem>>(StringComparer.Ordinal);
        if (!fields.TryGetValue(lastName, out var list2)) fields[lastName] = list2 = [];
        list2.Add(problem);
        if (record is not null)
        {
            if (!byObject.TryGetValue(record, out var all)) byObject[record] = all = [];
            all.Add(problem);
        }
        targets[problem] = new LinkTarget(section, key);
    }

    private static PropertyInfo? Find(Type type, string jsonName) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(p => string.Equals(NodeFactory.DisplayName(p), jsonName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Места у поля объекта.</summary>
    public IReadOnlyList<ConfigProblem> For(object owner, string property) =>
        byField.TryGetValue(owner, out var fields) && fields.TryGetValue(property, out var list) ? list : [];

    /// <summary>Места у записи целиком (любое её поле, включая вложенные ссылки) — метка строки таблицы.</summary>
    public IReadOnlyList<ConfigProblem> ForRecord(object record) => byObject.TryGetValue(record, out var list) ? list : [];

    /// <summary>Раздел и запись места — для «Перейти» из «Проблем» и полосы.</summary>
    public LinkTarget TargetOf(ConfigProblem problem) => targets.TryGetValue(problem, out var target) ? target : new LinkTarget(null, null);
}
