# v77–v84 — скрипты Lua: метаданные, вкладка «Правила», шаблоны кода

Задачи И10 (`docs/backlog.md`). Макет 31 (`docs/design/31-rules-tree.html`). **[тяжёлая] [формат] [дизайн]**

**Состояние:** разбивка на две линии — по слову Влада 23.12. Утверждено 23.12: шаблон из двух файлов, макет 31, блок `script { … }` вместо `rules.disabled`, запись `{{имя}}` и `{{...место}}`. Макет проверяется на практике, замечания возможны. **Ждёт решения:** id находок шаблона (нужно к v80).

## Перечень

| Версия | Задача | Кто | После | Готово, когда |
|---|---|---|---|---|
| v77 | Метаданные `script`, вложенные папки, `enabled` вместо `rules.disabled` | Claude | — | выключенный в заголовке скрипт не выполняется, тип и запуск учитываются, ошибка в заголовке — с файлом и строкой |
| v78 | Движок сравнения со структурой, профили C# и TypeScript/TSX | Астра | — | `TemplateMatcher` проходит таблицу примеров, c4gen его ещё не вызывает |
| v79 | Вкладка: дерево, поиск, фильтры, свойства скрипта | Claude | v77 | сценарии 1–3 и 8–9 макета работают на 1280 и 1440 |
| v80 | Проверка по шаблону: `c4gen template check`, находки в «Качестве» | Астра | v77, v78 | нарушение видно в CLI, SARIF и «Качестве», принимается в базу и `quality.ignore` |
| v81 | Вкладка: групповые операции, перенос, переименование, отмена | Claude | v79 | сценарии 5–6 макета; у шаблона действие меняет оба файла |
| v82 | Свод правил: `forbid`, `require`, `check`, тип `check`, библиотеки `use` | Астра | v80 | правила примера «обработчик Wolverine» дают находки со строкой |
| v83 | Создание файла: `c4gen template new` | Астра | v80 | созданный файл проходит `template check`; существующий не перезаписывается |
| v84 | Шаблоны в Desktop: две вкладки редактора, форма создания | Claude | v81, v83 | сценарий 7 макета, создание файла из окна |

```
Claude   v77 ──► v79 ──► v81 ────────► v84
           │                            ▲
           ▼                            │
Астра    v78 ──► v80 ──► v82            │
                  └────► v83 ───────────┘
```

v77 и v78 идут одновременно. Одна версия — одна ветка от свежей `feature/i10-lua-scripts` и один PR в неё (решение Влада 23.12). В main фича-ветка идёт целиком, сливает Влад. CI на PR в фича-ветку сам не запускается: прогон — `workflow_dispatch` на своей ветке. Номера закреплены за задачами: порядок слияния может отличаться от порядка номеров.

## Чьи файлы

| Область | Кто правит |
|---|---|
| `Core/Rules/ScriptHeader*.cs` (новое), `RuleRunner.cs`, `Config/C4GenConfig.cs`, `Config/ConfigChanges.cs` | Claude |
| `src/Tools.C4Gen.Desktop/**`, `docs/design/**`, `tests/Tools.C4Gen.VisualChecks/**` | Claude |
| `Core/Templates/**` (новое), `Core/Quality/QualityAnalyzer.cs`, `Core/Quality/QualityRules.cs` | Астра |
| `Cli/Program.cs`, `Cli/Cli/CliOptions.cs`, новый `Cli/TemplateCommands.cs` | Астра |
| `Core/Rules/RuleHost.cs`, `RulesApi*.cs`, `docs/rules/**`, `Cli/Commands.cs`, `Cli/Worker.cs`, `Cli/RulesPayload.cs` | v77 — Claude; после её слияния — Астра |
| `CHANGELOG.md`, `docs/backlog.md` | каждый добавляет только блок своей версии |

Нужна правка в чужом файле — не делать её у себя, а описать в PR.

## Стык 1: заголовок скрипта (v77 → v80, v82)

```csharp
namespace Tools.C4Gen.Rules;

public enum ScriptType { Model, Check, Template, Library }

[Flags]
public enum ScriptRun { None = 0, Generate = 1, Analyze = 2 }

public sealed record ScriptApplies(IReadOnlyList<string> Files, IReadOnlyList<string> Except);

public sealed record ScriptHeader(string Title, ScriptType Type, bool Enabled, ScriptRun Run,
    ScriptApplies? Applies, IReadOnlyList<string> Tags);

public sealed record ScriptProblem(int Line, string Message);

/// Header всегда заполнен: без блока script это Model + Generate, title — первый комментарий.
/// Found: блок есть в начале файла.
public sealed record ScriptHeaderResult(ScriptHeader Header, IReadOnlyList<ScriptProblem> Problems, bool Found);

public static class ScriptHeaderReader
{
    public static ScriptHeaderResult Read(string name, string code);
}
```

- Заголовок читается без выполнения скрипта; в нём только значения.
- `RuleRunner.ListFiles` отдаёт `Header` и `Problems` вместе с файлом, `Generates` — участвует ли скрипт в генерации. Скрипт с ошибкой в заголовке не выполняется.
- v77 регистрирует в Lua функцию `script`, при выполнении она ничего не делает. `template`, `language`, `use` добавляет вторая линия.

## Стык 2: шаблоны для Desktop (v83 → v84)

```csharp
namespace Tools.C4Gen.Templates;

public sealed record TemplateParameter(string Name, string? Default);
public sealed record TemplatePlan(string Path, string Text, IReadOnlyList<string> Problems);

public static class TemplateWriter
{
    public static IReadOnlyList<TemplateParameter> Parameters(TemplateDefinition template);
    /// Ничего не пишет: путь и текст показываются до записи.
    public static TemplatePlan Plan(TemplateDefinition template, IReadOnlyDictionary<string, string> values, string rootDir);
    /// Пишет только новый файл внутри rootDir.
    public static void Write(TemplatePlan plan, string rootDir);
}
```

Desktop обращается к c4gen через worker, поэтому v83 добавляет команду worker `template` с режимами `list`, `plan`, `write`.

Меняется стык — сначала правка этого плана, потом код.

## v77. Метаданные и папки (Claude)

- Поля: `title`, `type`, `enabled`, `run`, `applies = { files, except }`, `tags`. Неизвестное поле и неверное значение — ошибка со строкой.
- Допустимый `run`: model — generate; check — generate, analyze; template — analyze; library — нет.
- `rules.files` по умолчанию `.c4gen/rules/**/*.lua`. Поле `rules.disabled` удаляется, миграции нет: старый конфиг останавливается на строгой загрузке.
- `--only` запускает и выключенные скрипты, как сейчас. Одинаковые имена в разных папках различаются путём.
- В той же версии: Acme, `c4gen.example.jsonc`, `Help/18-rules.md`, `docs/rules`, README, переключатель на вкладке. Рабочий конфиг: убрать `rules.disabled`, поставить `enabled = false` в скриптах.

## v79, v81, v84. Desktop (Claude)

По макету 31. Дерево, поиск и фильтры — класс Core без WPF под тестами, как `QualityFacets`; окно остаётся тонким.

## v78, v80, v82, v83. Шаблоны (Астра)

Задание целиком — [v78-templates-astra.md](v78-templates-astra.md).
