namespace Tools.C4Gen.Rules;

/// <summary>По чему разложены скрипты. Файлы на диске при этом не двигаются.</summary>
public enum ScriptGroup { Folder, Type, Run, Tag }

/// <summary>Фильтр состояния: любые, выключенные, с ошибкой или пустым результатом.</summary>
public enum ScriptState { Any, Off, Problems }

/// <summary>Замечание к скрипту по метаданным или последней проверке.</summary>
public enum ScriptIssue { None, Warning, Error }

/// <param name="Path">Путь от папки правил через «/».</param>
/// <param name="Structure">Текст файла структуры у шаблона: поиск идёт и по нему.</param>
public sealed record ScriptItem(string Path, ScriptHeader Header, string Code, ScriptIssue Issue = ScriptIssue.None, string Structure = "");

/// <param name="Text">Имя, папка, название, метка или строка скрипта. Без учёта регистра.</param>
public sealed record ScriptQuery(string Text = "", ScriptType? Type = null, ScriptState State = ScriptState.Any, ScriptGroup Group = ScriptGroup.Folder);

/// <summary>Строка дерева. Item = null — папка или группа.</summary>
/// <param name="Key">Постоянный ключ строки: по нему хранится свёрнутость и выделение.</param>
/// <param name="Count">Сколько скриптов внутри группы, со всеми вложенными папками.</param>
/// <param name="HasError">В группе есть включённый скрипт с ошибкой.</param>
/// <param name="Line">Строка скрипта, где найден текст поиска (с 1); 0 — совпало имя, название или метка.</param>
/// <param name="LineText">Найденная строка, обрезанная вокруг совпадения.</param>
/// <param name="InStructure">Строка найдена в файле структуры, а не в скрипте.</param>
public sealed record ScriptTreeRow(int Depth, string Key, string Title, ScriptItem? Item = null, bool Expanded = false, int Count = 0,
    bool HasError = false, int Line = 0, string LineText = "", bool InStructure = false);

/// <param name="Shown">Сколько скриптов прошло поиск и фильтры, включая скрытые в свёрнутых папках.</param>
/// <param name="Groups">Ключи всех групп: «Свернуть все».</param>
public sealed record ScriptTreeResult(IReadOnlyList<ScriptTreeRow> Rows, int Shown, IReadOnlyList<string> Groups);

/// <summary>Дерево вкладки «Правила»: папки, группировка, поиск и фильтры. Без WPF, поэтому проверяется тестами.</summary>
public static class ScriptTree
{
    /// <summary>Сколько символов оставить перед совпадением в длинной строке.</summary>
    private const int LineLead = 24;
    private const int LineLength = 160;

    public static string TypeTitle(ScriptType type) => type switch
    {
        ScriptType.Model => "Модель",
        ScriptType.Check => "Проверка",
        ScriptType.Template => "Шаблон",
        _ => "Библиотека",
    };

    public static string RunTitle(ScriptRun run) => run == ScriptRun.Generate ? "Генерация C4" : "Проверка качества";

    /// <param name="collapsed">Ключи свёрнутых групп. При поиске по тексту раскрыто всё.</param>
    /// <param name="keep">Путь скрипта, который виден независимо от фильтров: его правят прямо сейчас.</param>
    public static ScriptTreeResult Build(IReadOnlyList<ScriptItem> items, ScriptQuery query, IReadOnlySet<string> collapsed, string? keep = null)
    {
        var text = query.Text.Trim();
        var found = new List<Hit>();
        foreach (var item in items)
        {
            var hit = Find(item, text);
            var passes = hit is not null && (query.Type is null || item.Header.Type == query.Type) && InState(item, query.State);
            if (passes) found.Add(hit!);
            else if (string.Equals(item.Path, keep, StringComparison.OrdinalIgnoreCase)) found.Add(hit ?? new Hit(item, 0, ""));
        }
        found.Sort((a, b) => ComparePaths(a.Item.Path, b.Item.Path));

        var output = new Output(collapsed, OpenAll: text.Length > 0);
        if (query.Group == ScriptGroup.Folder) AddFolder(output, found, "", 0);
        else
            foreach (var (title, hits) in Grouped(found, query.Group))
                output.AddGroup($"{query.Group}:{title}", title, 0, hits,
                    key => { foreach (var hit in hits) output.AddItem(hit, 1, key, hit.Item.Path); });
        return new ScriptTreeResult(output.Rows, found.Count, output.Groups);
    }

    /// <summary>Ключи папок, в которых лежит скрипт: раскрыть, чтобы его было видно.</summary>
    public static IEnumerable<string> FoldersOf(string path)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1)) yield return FolderKey(path[..slash]);
    }

    private static string FolderKey(string folder) => $"{ScriptGroup.Folder}:{folder}";

    private sealed record Hit(ScriptItem Item, int Line, string LineText, bool InStructure = false);

    private sealed record Output(IReadOnlySet<string> Collapsed, bool OpenAll)
    {
        public List<ScriptTreeRow> Rows { get; } = [];
        public List<string> Groups { get; } = [];

        public void AddGroup(string key, string title, int depth, IReadOnlyCollection<Hit> hits, Action<string> content)
        {
            var expanded = OpenAll || !Collapsed.Contains(key);
            Rows.Add(new ScriptTreeRow(depth, key, title, Expanded: expanded, Count: hits.Count,
                HasError: hits.Any(h => h.Item is { Header.Enabled: true, Issue: ScriptIssue.Error })));
            Groups.Add(key);
            var visible = Rows.Count;
            content(key);
            // вложенные папки свёрнутой группы нужны в Groups, но не в строках
            if (!expanded) Rows.RemoveRange(visible, Rows.Count - visible);
        }

        public void AddItem(Hit hit, int depth, string group, string title) =>
            Rows.Add(new ScriptTreeRow(depth, group + "|" + hit.Item.Path, title, hit.Item, Line: hit.Line, LineText: hit.LineText, InStructure: hit.InStructure));
    }

    /// <summary>Сначала вложенные папки, потом файлы самой папки.</summary>
    private static void AddFolder(Output output, IReadOnlyList<Hit> hits, string folder, int depth)
    {
        var start = folder.Length == 0 ? 0 : folder.Length + 1;
        foreach (var group in hits.Where(h => h.Item.Path.IndexOf('/', start) >= 0)
                     .GroupBy(h => h.Item.Path[..h.Item.Path.IndexOf('/', start)], StringComparer.OrdinalIgnoreCase))
        {
            var inner = group.ToList();
            output.AddGroup(FolderKey(group.Key), group.Key[start..], depth, inner, _ => AddFolder(output, inner, group.Key, depth + 1));
        }
        foreach (var hit in hits.Where(h => h.Item.Path.IndexOf('/', start) < 0))
            output.AddItem(hit, depth, FolderKey(folder), hit.Item.Path[start..]);
    }

    private static IEnumerable<(string Title, List<Hit> Hits)> Grouped(List<Hit> found, ScriptGroup group)
    {
        IEnumerable<(string Title, List<Hit> Hits)> all;
        if (group == ScriptGroup.Type)
            all = Enum.GetValues<ScriptType>().Select(t => (TypeTitle(t), found.Where(h => h.Item.Header.Type == t).ToList()));
        else if (group == ScriptGroup.Run)
        {
            bool Library(Hit h) => h.Item.Header.Type == ScriptType.Library;
            List<Hit> Runs(ScriptRun run) => found.Where(h => !Library(h) && h.Item.Header.Enabled && h.Item.Header.Run.HasFlag(run)).ToList();
            all = new[]
            {
                (RunTitle(ScriptRun.Generate), Runs(ScriptRun.Generate)),
                (RunTitle(ScriptRun.Analyze), Runs(ScriptRun.Analyze)),
                ("Подключаются через use", found.Where(Library).ToList()),
                ("Выключены", found.Where(h => !Library(h) && !h.Item.Header.Enabled).ToList()),
            };
        }
        else
            all = found.SelectMany(h => h.Item.Header.Tags.Select(tag => (Tag: tag, Hit: h)))
                .GroupBy(x => x.Tag, x => x.Hit, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(g => (g.Key, g.ToList()))
                .Append(("Без меток", found.Where(h => h.Item.Header.Tags.Count == 0).ToList()));
        return all.Where(g => g.Hits.Count > 0);
    }

    private static bool InState(ScriptItem item, ScriptState state) => state switch
    {
        ScriptState.Off => !item.Header.Enabled,
        ScriptState.Problems => item.Header.Enabled && item.Issue != ScriptIssue.None,
        _ => true,
    };

    /// <summary>null — не подходит. Имя, название и метки важнее текста: тогда строка кода не показывается.</summary>
    private static Hit? Find(ScriptItem item, string text)
    {
        bool Has(string value) => value.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (text.Length == 0 || Has(item.Path) || Has(item.Header.Title) || item.Header.Tags.Any(Has)) return new Hit(item, 0, "");
        return Find(item, item.Code, text, inStructure: false) ?? Find(item, item.Structure, text, inStructure: true);
    }

    private static Hit? Find(ScriptItem item, string source, string text, bool inStructure)
    {
        var number = 0;
        foreach (var raw in source.Split('\n'))
        {
            number++;
            var line = raw.Trim();
            var at = line.IndexOf(text, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            var from = at > LineLead * 2 ? at - LineLead : 0;
            var length = Math.Min(line.Length - from, Math.Max(LineLength, at - from + text.Length));
            return new Hit(item, number, (from > 0 ? "…" : "") + line.Substring(from, length), inStructure);
        }
        return null;
    }

    private static int ComparePaths(string a, string b)
    {
        // «/» меньше любого символа имени: папка messaging не перемешивается с messaging-old
        var order = string.Compare(a.Replace('/', '\u0001'), b.Replace('/', '\u0001'), StringComparison.OrdinalIgnoreCase);
        return order != 0 ? order : string.CompareOrdinal(a, b);
    }
}
