using MoonSharp.Interpreter;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Templates;

internal sealed class QualityLua(IReadOnlyList<RuleRunner.RuleFileInfo> files, RuleLimits limits)
{
    private readonly Dictionary<string, LanguageProfile> languages = new(StringComparer.OrdinalIgnoreCase);
    internal LanguageProfile? Language(string name) => LanguageProfile.ForTemplate(name) ??
        (name.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)
            ? languages.GetValueOrDefault(Path.GetExtension(name[..^4])) : null);

    internal static string Required(Table t, string key) =>
        t.Get(key) is { Type: DataType.String, String: { } s } && !string.IsNullOrWhiteSpace(s)
            ? s : throw new ScriptRuntimeException($"Укажите строку {key}");

    internal static IEnumerable<DynValue> Array(DynValue value, string name)
    {
        if (value.Type != DataType.Table || value.Table.Pairs.Count() != value.Table.Length)
            throw new ScriptRuntimeException($"{name}: нужен массив");
        for (int i = 1; i <= value.Table.Length; i++) yield return value.Table.Get(i);
    }

    private void AddLanguage(Table spec)
    {
        string id = Required(spec, "id");
        var extensions = spec.Get("extensions").IsNil() ? new[] { id }
            : Array(spec.Get("extensions"), "extensions").Select(v => v.String ?? "").ToArray();
        var quotes = Array(spec.Get("strings"), "strings").Select(v => v.String is { Length: 1 } s
            ? s[0] : throw new ScriptRuntimeException("strings: укажите одиночные символы")).ToArray();
        if (extensions.Length == 0) throw new ScriptRuntimeException("extensions: пустой список");
        var profile = new LanguageProfile(id, extensions, spec.Get("comment").String ?? "", new string(quotes),
            spec.Get("indent").Boolean);
        foreach (var ext in extensions)
        {
            string key = "." + ext.TrimStart('.');
            if (key.Length == 1 || Language("x" + key + ".tpl") != null)
                throw new ScriptRuntimeException($"language: недопустимое или повторное расширение {ext}");
            languages.Add(key, profile);
        }
    }

    internal void Register(Script lua)
    {
        lua.Globals.Set("language", DynValue.NewCallback((_, a) =>
        {
            if (a[0].Type != DataType.Table) throw new ScriptRuntimeException("language: нужна таблица");
            AddLanguage(a[0].Table);
            return DynValue.Nil;
        }));
        lua.Globals.Set("__library", DynValue.NewCallback((_, a) =>
        {
            string? name = a[0].String;
            var found = files.Where(f => f.Header.Type == ScriptType.Library && f.Header.Enabled &&
                TemplateDefinition.Name(f).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count != 1) throw new ScriptRuntimeException($"use: нужна одна включённая библиотека «{name}», найдено {found.Count}");
            var file = found[0];
            if (file.Problems.FirstOrDefault() is { } problem)
                throw new ScriptRuntimeException($"{file.Name}:{problem.Line}: {problem.Message}");
            var info = new FileInfo(file.FullPath);
            if (info.Length > limits.MaxFileBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ScriptRuntimeException($"use: недоступна библиотека {file.Name}");
            // Объявление библиотеки уже прочитано. Не расходуем заголовок вызывающего скрипта.
            return lua.LoadString("local script = function() end; " + File.ReadAllText(file.FullPath), null, file.Name);
        }));
        // Вызов библиотеки остаётся в той же сопрограмме под общим тайм-аутом.
        lua.DoString("""
            local load, loaded, loading = __library, {}, {}
            __library = nil
            function use(name)
              local key = string.lower(name)
              if loading[key] then error("use: цикл библиотек " .. name) end
              if not loaded[key] then
                loading[key] = true
                load(name)()
                loaded[key], loading[key] = true, nil
              end
            end
            """);
    }
}
