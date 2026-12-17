using System.Text;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Output;

/// <summary>Файл <c>manual/*.c4</c>, где встречается id, и сколько раз (0.7.18). Путь — от папки модели, с «/»: <c>manual/manual.c4</c>.</summary>
public sealed record ManualHit(string File, int Count);

/// <summary>Одно переименование в ручных файлах: какой id на какой и в каких файлах (пути как у <see cref="ManualHit.File"/>) — только в них.</summary>
public sealed record ManualRename(string Old, string New, IReadOnlyList<string> Files);

/// <summary>
/// Переименования в <c>manual/*.c4</c>, которые ждут сохранения (0.7.18, решение 17.12): пользователь подтвердил файлы в диалоге,
/// но файлы пишутся вместе с c4gen.json — по «Сохранить», а отмена в полосе состояния убирает и их. Порядок добавления
/// сохраняется: применяются они в том же порядке. Цепочка a → b, затем b → c — одно переименование a → c (файл, где на момент
/// второго вопроса ещё стоит «a», в поиск по «b» не попал бы); вернули как было (a → b → a) — переименования нет.
/// </summary>
public sealed class ManualRenamePlan
{
    private readonly List<ManualRename> items = [];

    public IReadOnlyList<ManualRename> Items => items;

    public bool IsEmpty => items.Count == 0;

    /// <summary>Сколько разных файлов будет переписано.</summary>
    public int FileCount => items.SelectMany(i => i.Files).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    /// <summary>Добавить переименование. Без файлов и без смены id — ничего не добавляет (кроме склейки цепочки).</summary>
    public void Add(string oldId, string newId, IEnumerable<string> files)
    {
        oldId = oldId.Trim();
        newId = newId.Trim();
        var list = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var chain = items.FindIndex(i => string.Equals(i.New, oldId, StringComparison.Ordinal));
        if (chain >= 0)
        {
            var first = items[chain];
            if (string.Equals(first.Old, newId, StringComparison.Ordinal)) items.RemoveAt(chain);
            else items[chain] = first with { New = newId, Files = first.Files.Concat(list).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
            return;
        }
        if (list.Count > 0 && !string.Equals(oldId, newId, StringComparison.Ordinal)) items.Add(new ManualRename(oldId, newId, list));
    }

    /// <summary>Отменить одно переименование (кнопка «Вернуть» в «Что изменится»).</summary>
    public bool Remove(ManualRename item) => items.Remove(item);

    public void Clear() => items.Clear();

    /// <summary>Записать все переименования; возвращает изменённые файлы (<see cref="ManualRefs.Apply"/>).</summary>
    public IReadOnlyList<string> Apply(string outDir) => ManualRefs.Apply(outDir, items);
}

/// <summary>
/// «Переименовать везде» в ручных файлах (0.7.18): ссылки на запись реестра в <c>manual/*.c4</c> ищутся по тексту и меняются
/// только по подтверждению пользователя. Только ресурсы и внешние системы: у них нет проекта, и <see cref="IdMigration"/>
/// их при генерации не переписывает (сервисы и фронты он переписывает сам — по проекту).
/// Совпадение — id как имя элемента: не часть длиннейшего имени (<c>redis_cache</c>, <c>my-redis</c>), не после точки
/// (<c>internal.redis</c> — другой элемент), не внутри строки <c>'...'</c>, <c>"..."</c> и комментария. Регистр важен: LikeC4 его различает.
/// </summary>
public static class ManualRefs
{
    /// <summary>Файлы <c>manual/*.c4</c> (в том числе во вложенных папках), где встречается id.</summary>
    public static IReadOnlyList<ManualHit> Find(string outDir, string id)
    {
        var hits = new List<ManualHit>();
        if (string.IsNullOrWhiteSpace(id)) return hits;
        foreach (var file in Files(outDir))
        {
            var text = Read(file);
            if (text is null) continue;
            var count = Matches(text, id.Trim()).Count;
            if (count > 0) hits.Add(new ManualHit(Relative(outDir, file), count));
        }
        return hits;
    }

    /// <summary>Текст с id, заменённым на новый (вне строк и комментариев); <paramref name="count"/> — сколько замен.</summary>
    public static string Replace(string text, string oldId, string newId, out int count)
    {
        var matches = Matches(text, oldId.Trim());
        count = matches.Count;
        if (count == 0) return text;
        var result = new StringBuilder(text.Length + count * Math.Max(0, newId.Length - oldId.Length));
        var last = 0;
        foreach (Match match in matches)
        {
            result.Append(text, last, match.Index - last).Append(newId.Trim());
            last = match.Index + match.Length;
        }
        result.Append(text, last, text.Length - last);
        return result.ToString();
    }

    /// <summary>
    /// Переписать файлы: у каждого переименования — только его файлы (пути как у <see cref="ManualHit.File"/>), в порядке списка,
    /// по тому тексту, что лежит на диске сейчас, — поэтому файл, изменённый руками за время ожидания, не откатывается.
    /// Файлы вне <c>manual/</c> не трогаются. Возвращает изменённые файлы.
    /// </summary>
    public static IReadOnlyList<string> Apply(string outDir, IReadOnlyList<ManualRename> renames)
    {
        var written = new List<string>();
        var manualDir = Path.GetFullPath(Path.Combine(outDir, "manual")) + Path.DirectorySeparatorChar;
        foreach (var relative in renames.SelectMany(r => r.Files).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var full = Path.GetFullPath(Path.Combine(outDir, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(manualDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) continue;
            var text = File.ReadAllText(full);
            var replaced = text;
            foreach (var rename in renames.Where(r => r.Files.Contains(relative, StringComparer.OrdinalIgnoreCase)))
                replaced = Replace(replaced, rename.Old, rename.New, out _);
            if (replaced == text) continue;
            File.WriteAllText(full, replaced, new UTF8Encoding(false));
            written.Add(Relative(outDir, full));
        }
        return written;
    }

    private static IEnumerable<string> Files(string outDir)
    {
        var manualDir = Path.Combine(outDir, "manual");
        if (!Directory.Exists(manualDir)) return [];
        return Directory.EnumerateFiles(manualDir, "*.c4", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Relative(string outDir, string file) => Path.GetRelativePath(outDir, file).Replace('\\', '/');

    private static string? Read(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static MatchCollection Matches(string text, string id) =>
        new Regex(@"(?<![\w.\-])" + Regex.Escape(id) + @"(?![\w\-])", RegexOptions.CultureInvariant).Matches(Code(text));

    /// <summary>
    /// Текст той же длины, где строки и комментарии заменены пробелами: по нему ищется имя, а замена идёт по тем же позициям
    /// в настоящем тексте. Строка — до закрывающей кавычки (учитывается «\»), комментарий «//» — до конца строки.
    /// </summary>
    internal static string Code(string text)
    {
        var chars = text.ToCharArray();
        var i = 0;
        while (i < chars.Length)
        {
            var c = chars[i];
            var next = i + 1 < chars.Length ? chars[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < chars.Length && chars[i] != '\n') chars[i++] = ' ';
            }
            else if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? chars.Length : end + 2;
                for (; i < end; i++) if (chars[i] != '\n') chars[i] = ' ';
            }
            else if (c is '\'' or '"')
            {
                chars[i++] = ' ';
                while (i < chars.Length && chars[i] != c)
                {
                    if (chars[i] == '\\' && i + 1 < chars.Length) chars[i++] = ' ';
                    if (chars[i] != '\n') chars[i] = ' ';
                    i++;
                }
                if (i < chars.Length) chars[i++] = ' ';
            }
            else i++;
        }
        return new string(chars);
    }
}
