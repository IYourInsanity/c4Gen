using System.Text;
using System.Text.RegularExpressions;
using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Rules;

/// <summary>Один файл до и после операции. null — файла нет.</summary>
public sealed record ScriptFileChange(string Path, byte[]? Before, byte[]? After);

/// <summary>Операция с файлами скриптов. Содержимое хранится целиком, поэтому её можно отменить.</summary>
/// <param name="Title">Для кнопки отмены: «перенос 3 скриптов».</param>
/// <param name="Scripts">Где скрипт лежал и где лежит теперь; при удалении To = null.</param>
public sealed record ScriptOperation(string Title, IReadOnlyList<ScriptFileChange> Changes, IReadOnlyList<(string From, string? To)> Scripts)
{
    public ScriptOperation Inverse() => new(Title, Changes.Select(c => new ScriptFileChange(c.Path, c.After, c.Before)).ToList(),
        Scripts.Where(s => s.To is not null).Select(s => (s.To!, (string?)s.From)).ToList());
}

/// <summary>
/// Перенос, переименование, копирование и удаление скриптов. Структура шаблона (<c>имя.cs.tpl</c>) идёт вместе со своим скриптом.
/// Методы только готовят операцию; на диск пишет <see cref="Apply"/>.
/// </summary>
public static partial class ScriptFiles
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    /// <summary><c>file "имя.cs.tpl"</c> — так шаблон называет соседний файл структуры.</summary>
    [GeneratedRegex("""\bfile\s*\(?\s*(["'])(?<name>[^"'/\\\r\n]+\.tpl)\1""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    /// <summary>Файлы структуры рядом со скриптом: с тем же именем или названные в нём через file.</summary>
    public static IReadOnlyList<string> Structures(string script)
    {
        var folder = Path.GetDirectoryName(script)!;
        if (!Directory.Exists(folder)) return [];
        var named = References(File.Exists(script) ? File.ReadAllText(script) : "");
        var stems = Directory.EnumerateFiles(folder, "*.lua").Select(f => Path.GetFileNameWithoutExtension(f)).ToList();
        return Directory.EnumerateFiles(folder, "*.tpl")
            .Where(f => named.Contains(Path.GetFileName(f)) || Paths.Equals(OwnerOf(Path.GetFileName(f), stems), Path.GetFileNameWithoutExtension(script)))
            .Order(Paths).ToList();
    }

    /// <summary>
    /// Структура для редактора: файл, названный в тексте или черновике, даже если его ещё нет; без ссылки — файл с именем скрипта.
    /// </summary>
    public static string? StructureOf(string script, string code)
    {
        var folder = Path.GetDirectoryName(script)!;
        var name = Reference().Matches(code).Select(m => m.Groups["name"].Value).FirstOrDefault();
        if (name is not null) return name.Any(c => c < 32 || "<>:\"|?*".Contains(c)) ? null : Path.Combine(folder, name);
        var stem = Path.GetFileNameWithoutExtension(script);
        return Structures(script).FirstOrDefault(f => Path.GetFileName(f).StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Перенести скрипты в папку вместе со структурой.</summary>
    public static ScriptOperation Move(IReadOnlyList<string> scripts, string folder)
    {
        var moved = scripts.Where(s => !Paths.Equals(Path.GetDirectoryName(s), folder)).ToList();
        var plan = new Plan();
        foreach (var script in moved)
        {
            foreach (var structure in Structures(script)) plan.Move(structure, Path.Combine(folder, Path.GetFileName(structure)), keep: SharedWith(structure, moved));
            plan.Move(script, Path.Combine(folder, Path.GetFileName(script)));
        }
        return plan.Build("перенос", moved.Select(s => (s, (string?)Path.Combine(folder, Path.GetFileName(s)))).ToList());
    }

    /// <summary>Новое имя в той же папке. Структура с именем скрипта тоже переименовывается, ссылка file в скрипте исправляется.</summary>
    public static ScriptOperation Rename(string script, string name) => Renamed(script, name, copy: false);

    /// <summary>Копия рядом. У копии шаблона своя структура.</summary>
    public static ScriptOperation Duplicate(string script, string name) => Renamed(script, name, copy: true);

    public static ScriptOperation Delete(IReadOnlyList<string> scripts)
    {
        var plan = new Plan();
        foreach (var script in scripts)
        {
            foreach (var structure in Structures(script))
                if (!SharedWith(structure, scripts)) plan.Set(structure, null);
            plan.Set(script, null);
        }
        return plan.Build("удаление", scripts.Select(s => (s, (string?)null)).ToList());
    }

    /// <summary>Изменить текст скриптов. edit возвращает null, если файл менять нельзя, — такой пропускается. BOM сохраняется.</summary>
    public static ScriptOperation Edit(string title, IReadOnlyList<string> scripts, Func<string, string?> edit)
    {
        var plan = new Plan();
        var edited = new List<(string, string?)>();
        foreach (var script in scripts)
        {
            var bytes = File.ReadAllBytes(script);
            if (Rewrite(bytes, edit) is not { } changed || changed.AsSpan().SequenceEqual(bytes)) continue;
            plan.Set(script, changed);
            edited.Add((script, script));
        }
        return plan.Build(title, edited);
    }

    /// <summary>
    /// Записать операцию. Сначала проверяется, что файлы те же, что при подготовке, и новые пути свободны; при ошибке записи всё возвращается.
    /// </summary>
    /// <exception cref="C4GenException">Файлы успели измениться: ничего не записано.</exception>
    public static void Apply(ScriptOperation operation)
    {
        foreach (var change in operation.Changes)
        {
            if (Directory.Exists(change.Path)) throw new C4GenException($"{Path.GetFileName(change.Path)}: такая папка уже есть.");
            var disk = File.Exists(change.Path) ? File.ReadAllBytes(change.Path) : null;
            if (Same(disk, change.Before)) continue;
            throw new C4GenException(change.Before is null ? $"{Path.GetFileName(change.Path)} уже существует." : $"{Path.GetFileName(change.Path)} изменён или удалён снаружи.");
        }
        var done = new List<ScriptFileChange>();
        try
        {
            // сначала новые файлы, потом удаление: сбой не оставит скрипт без единой копии
            foreach (var change in operation.Changes.OrderBy(c => c.After is null))
            {
                // занятый в последний момент путь — чужой файл: возвращать нечего
                if (change.Before is not null || !File.Exists(change.Path)) done.Add(change);
                Put(change.Path, change.After, isNew: change.Before is null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var change in done.AsEnumerable().Reverse())
                try
                {
                    Put(change.Path, change.Before, isNew: false);
                }
                catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
                {
                    // остальное всё равно возвращаем; причину сообщит исходная ошибка
                }
            throw;
        }
    }

    private static void Put(string path, byte[]? content, bool isNew)
    {
        if (content is null)
        {
            File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, isNew ? FileMode.CreateNew : FileMode.Create, FileAccess.Write);
        stream.Write(content);
    }

    private static ScriptOperation Renamed(string script, string name, bool copy)
    {
        var folder = Path.GetDirectoryName(script)!;
        var stem = Path.GetFileNameWithoutExtension(script);
        var target = Path.Combine(folder, name + ".lua");
        if (File.Exists(target)) throw new C4GenException($"{name}.lua уже существует.");
        var plan = new Plan();
        var names = new Dictionary<string, string>(Paths);
        foreach (var structure in Structures(script).Where(s => Path.GetFileName(s).StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)))
        {
            var file = Path.GetFileName(structure);
            names[file] = name + file[stem.Length..];
            plan.Move(structure, Path.Combine(folder, names[file]), keep: copy || SharedWith(structure, new[] { script }));
        }
        var before = File.ReadAllBytes(script);
        plan.Set(target, names.Count == 0 ? before : Rewrite(before, code => Reference().Replace(code, match =>
        {
            var old = match.Groups["name"];
            return names.TryGetValue(old.Value, out var renamed)
                ? match.Value[..(old.Index - match.Index)] + renamed + match.Value[(old.Index - match.Index + old.Length)..]
                : match.Value;
        })));
        if (!copy) plan.Set(script, null);
        return plan.Build(copy ? "копия" : "переименование", new[] { (script, (string?)target) });
    }

    private static HashSet<string> References(string code) => Reference().Matches(code).Select(m => m.Groups["name"].Value).ToHashSet(Paths);

    /// <summary>Чья структура: самое длинное подходящее имя. a.b.cs.tpl принадлежит a.b.lua, а не a.lua.</summary>
    private static string? OwnerOf(string structure, IReadOnlyList<string> stems) =>
        stems.Where(s => structure.StartsWith(s + ".", StringComparison.OrdinalIgnoreCase)).MaxBy(s => s.Length);

    /// <summary>На структуру ссылается скрипт вне операции: оригинал остаётся на месте.</summary>
    private static bool SharedWith(string structure, IReadOnlyList<string> operation) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(structure)!, "*.lua")
            .Any(f => !operation.Contains(f, Paths) && References(File.ReadAllText(f)).Contains(Path.GetFileName(structure)));

    private static byte[]? Rewrite(byte[] bytes, Func<string, string?> edit)
    {
        var mark = Encoding.UTF8.GetPreamble();
        var marked = bytes.AsSpan().StartsWith(mark);
        if (edit(Encoding.UTF8.GetString(bytes, marked ? mark.Length : 0, bytes.Length - (marked ? mark.Length : 0))) is not { } text) return null;
        var content = Encoding.UTF8.GetBytes(text);
        return marked ? mark.Concat(content).ToArray() : content;
    }

    private static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    private sealed class Plan
    {
        private readonly Dictionary<string, ScriptFileChange> changes = new(Paths);

        public void Set(string path, byte[]? after)
        {
            var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
            if (after is not null && changes.TryGetValue(path, out var planned) && planned.After is not null && !Same(planned.After, after))
                throw new C4GenException($"Два файла получат одно имя {Path.GetFileName(path)}.");
            changes[path] = new ScriptFileChange(path, before, after);
        }

        public void Move(string from, string to, bool keep = false)
        {
            if (File.Exists(to)) throw new C4GenException($"{Path.GetFileName(to)} уже существует.");
            if (changes.TryGetValue(to, out var planned) && planned.After is not null && !(keep || from.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)))
                throw new C4GenException($"Два файла получат одно имя {Path.GetFileName(to)}.");
            Set(to, File.ReadAllBytes(from));
            if (!keep) Set(from, null);
        }

        public ScriptOperation Build(string title, IReadOnlyList<(string From, string? To)> scripts) => new(title, changes.Values.ToList(), scripts);
    }
}
