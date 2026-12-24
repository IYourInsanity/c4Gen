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
| v83 | Создание файла: `c4gen template new` | Астра | v80 | перед записью проверяется структура v78; существующий не перезаписывается |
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

Решения 24.12.2026. По имени проекта ищем единственную папку внутри профиля. При неоднозначности пользователь указывает относительный путь. Имя папки подставляется в `{{project}}`, путь в `{{project_dir}}`. Перед записью обязательна проверка структуры v78. Правила v82 запускаются отдельно через `template check`.

Для v84 worker принимает по одному JSON-объекту на строку. Примеры для рабочего каталога в корне профиля:

```json
{"id":"1","cmd":"template","mode":"list","inputs":["."]}
{"id":"2","cmd":"template","mode":"plan","inputs":["."],"name":"integration-handler","values":{"project":"Acme.History.Api","event":"PaymentRefunded"}}
{"id":"3","cmd":"template","mode":"write","inputs":["."],"name":"integration-handler","values":{"project":"Acme.History.Api","event":"PaymentRefunded"}}
```

- Ответы содержат `id`, `type: "template"` и `mode`. Ошибки запроса и ввода-вывода могут вернуться стандартным ответом `type: "error"`.
- `list` возвращает `templates[]` активных шаблонов с путём. Поля элемента — `name`, `title`, `parameters[]` и `problems[]`. Параметр содержит `name` и `default`. Значение null означает обязательный ввод, пустая строка — необязательное место. При ошибке загрузки показать `problems`.
- `plan` и `write` возвращают `path` относительно профиля, `text`, `problems[]` и `written`. При изменении значений повторить `plan`. Отправлять `write` только по действию пользователя с теми же именем и значениями. Worker заново читает шаблон и проверяет результат. Путь и текст клиента для записи не используются. Открывать созданный файл только при `written: true`.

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
