namespace Tools.C4Gen.Rules;

/// <summary>Содержимое папки правил для c4gen rules init.</summary>
public static class RuleScaffold
{
    /// <returns>Имя файла, текст и перезаписывать ли (c4gen.d.lua — да: он следует за версией c4gen).</returns>
    public static IEnumerable<(string File, string Text, bool Overwrite)> Files()
    {
        yield return ("c4gen.d.lua", RulesApi.LuaDefinitions(), true);
        yield return (".luarc.json", LuaRc, false);
        yield return ("README.md", Readme, false);
    }

    /// <summary>Настройки Lua Language Server: Lua 5.2, без библиотек, которых нет в песочнице.</summary>
    public const string LuaRc = """
        {
          "$schema": "https://raw.githubusercontent.com/LuaLS/vscode-lua/master/setting/schema.json",
          "runtime.version": "Lua 5.2",
          "runtime.builtin": {
            "io": "disable",
            "os": "disable",
            "debug": "disable",
            "package": "disable",
            "coroutine": "disable"
          },
          "diagnostics.disable": ["lowercase-global"]
        }

        """;

    public const string Readme = """
        # Правила проекта c4gen

        Короткие файлы на Lua: факты анализаторов → связи, контракты, поправки модели. Выполняются при каждой генерации.

        - Скрипты можно раскладывать по папкам. В начале файла — блок `script { title = "…", type = "model", enabled = true, run = { "generate" }, tags = { "…" } }`; `enabled = false` выключает скрипт.
        - `c4gen rules facts` — какие факты есть; `c4gen rules facts grpc_client --where "file_not=**/obj/**"` — сами факты.
        - `c4gen rules new grpc --from grpc` — правило из заготовки (grpc, grpc-sdk, yarp, endpoints, events, manual).
        - `c4gen rules test --watch --only grpc` — сохранили файл — увидели, что правило добавило и какие ключи остались без пары.
        - `c4gen explain <элемент>` — у связи от правила первое доказательство — `файл:строка — правило`.

        Подсказки в VS Code: расширение «Lua» (sumneko) читает `c4gen.d.lua` из этой папки. Файл обновляет `c4gen rules init`.

        Справка: docs/rules/README.md в репозитории c4gen или раздел «Правила проекта» в справке Desktop.

        """;
}
