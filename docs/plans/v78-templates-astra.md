# Задание для Астры 6.3: шаблоны кода в c4gen (v78, v80, v82, v83)

Документ самодостаточный: история обсуждения не нужна. Вторую линию (метаданные скриптов и Desktop: v77, v79, v81, v84) параллельно делает Claude.

## Контекст

c4gen (.NET 10, C#) строит модель архитектуры C4 из исходного кода и проверяет качество. Репозиторий: `IYourInsanity/c4Gen`. Правила на Lua уже есть: MoonSharp 2.0.0 в песочнице, `src/Tools.C4Gen.Core/Rules`.

Новое: **шаблон — источник истины для одного вида файлов с кодом.** По нему c4gen проверяет существующие файлы и создаёт новые. Пример — обработчик интеграционного события Wolverine. Язык любой: движок не знает ни C#, ни Wolverine.

Шаблон — два файла рядом в `.c4gen/rules/`:

`messaging/integration-handler.cs.tpl`, структура:

```csharp
{{...usings}}

namespace {{...namespace}};

public sealed class {{event}}Handler
{
    {{...members}}

    public async Task Handle({{event}} message{{...deps}})
    {
        {{...body}}
    }
}
```

`messaging/integration-handler.lua`, метаданные и свод правил:

```lua
script {
  title = "Обработчик интеграционного события",
  type = "template",
  enabled = true,
  run = { "analyze" },
  applies = { files = "src/Services/**/*Handler.cs", except = "**/Features/**" },
  tags = { "wolverine", "события" },
}

template {
  path = "{{project_dir}}/{{event}}Handler.cs",
  text = file "integration-handler.cs.tpl",
  rules = {
    { id = "no-save", forbid = "SaveChangesAsync(", in_part = "body",
      message = "Транзакцией управляет Wolverine" },
    { id = "has-publisher", check = function(f)
        local found = facts.message_publish:where { value = f.event }
        if found:count() == 0 then return "Событие никто не публикует" end
      end },
  },
}
```

- `{{event}}` — **имя**: часть слова, одинаковая во всём файле.
- `{{...body}}` — **свободное место**: любой код со сбалансированными скобками, в том числе пустой.

## До начала

1. Прочитать `CLAUDE.md`, `PROMPT.md`, раздел «Состояние» в `docs/backlog.md`, `docs/rules/README.md`.
2. Утверждено Владом 23.12: шаблон из двух файлов, блок `script { … }`, запись `{{имя}}` и `{{...место}}`. v78 можно начинать.
3. Одна версия — одна ветка от свежей `feature/i10-lua-scripts` и один PR в неё. Сливает только Влад. Следующую версию без его слова не начинать.

## Границы

**Ваши файлы:** `src/Tools.C4Gen.Core/Templates/**` (новая папка), `Core/Quality/QualityAnalyzer.cs`, `Core/Quality/QualityRules.cs`, `Cli/Program.cs`, `Cli/Cli/CliOptions.cs`, новый `Cli/TemplateCommands.cs`, свои тесты.

**После слияния v77 также:** `Core/Rules/RuleHost.cs`, `RulesApi*.cs`, `docs/rules/**`, `Cli/Commands.cs`, `Cli/Worker.cs`, `Cli/RulesPayload.cs`.

**Не трогать:** `src/Tools.C4Gen.Desktop/**`, `docs/design/**`, `Core/Rules/RuleRunner.cs`, `Core/Rules/ScriptHeader*.cs`, `Core/Config/**`. Нужна правка там — описать её в PR.

`RuleRunner.Templates` уже существует и значит другое: заготовки новых правил Lua. Не переиспользовать и не переименовывать.

## v78. Движок сравнения (можно начинать, v77 не нужна)

Чистая библиотека без Lua, конфига и CLI.

```csharp
namespace Tools.C4Gen.Templates;

public sealed record LanguageProfile(string Id, IReadOnlyList<string> Extensions, /* комментарии, строки, */ bool Indent);
public sealed record TextSpan(int Start, int Length, int Line);
public sealed record TemplateMismatch(int Line, string Expected, string Actual);
public sealed record TemplateMatch(IReadOnlyDictionary<string, string> Names,
    IReadOnlyDictionary<string, TextSpan> Parts, TemplateMismatch? Mismatch);

public static class TemplateMatcher
{
    public static TemplateMatch Match(string template, string source, LanguageProfile profile, CancellationToken ct = default);
}
```

- Обе стороны делятся на лексемы: слово, строка, знак. Пробелы, переносы и комментарии не сравниваются. При `Indent = true` отступы превращаются в открывающую и закрывающую лексему.
- Строка — одна лексема. В шаблоне внутри строки допустимо имя: `"/api/{{entity}}"`.
- Имя запоминается при первом вхождении, дальше должно совпасть. Регистр важен.
- Свободное место берёт минимальный подходящий кусок и не выходит из своих скобок.
- Место ошибки — самое дальнее место, до которого дошло сравнение, а не первая неудача перебора.
- Перебор ограничен: запоминать пройденные состояния и проверять `ct`. Большой файл не должен подвешивать анализ.
- Профили в поставке: C# (включая `@""`, `$""`, `"""`), TypeScript/TSX (шаблонные строки, регулярные выражения, текст JSX с апострофом). Язык определяет расширение перед `.tpl`.

| Пример | Ожидание |
|---|---|
| Файл, созданный по шаблону | соответствует, `event = PaymentCreated` |
| В `Handle` другое событие | строка параметра, ожидалось `PaymentCreated` |
| `PaymentCreatedHandler.cs` из Acme как есть | строка 5: ожидалось `sealed`, стоит `static` |
| Другие отступы, скобка на той же строке, комментарии | соответствует |
| TS: `usePayment` вызывает `getHistory` | ожидалось `getPayment` |
| TSX с текстом `Don't` | сравнение не ломается |
| Python с профилем `Indent`, сломан отступ | ошибка |
| Скобка внутри строки и комментария | на баланс не влияет |
| Длинный файл с несколькими свободными местами | укладывается в секунды |

Подход проверен одноразовым прототипом на Python: структура C#, TypeScript и Python на коротких примерах. Имена внутри строк, JSX, регулярные выражения, raw-строки C# и скорость **не проверялись**, это главные риски версии.

## v80. Проверка по шаблону (после v77 и v78)

- Шаблоны: скрипты с `type = "template"`, включённые, `run` содержит `analyze`. Метаданные даёт `ScriptHeaderReader` из v77, контракт — в [v77-lua-scripts.md](v77-lua-scripts.md), «Стык 1».
- В Lua появляются `template { … }` и `file "имя"`. `file` читает только соседний файл внутри папки скриптов: без `..` и абсолютных путей.
- Файлы берутся по `applies`; без него шаблон ничего не проверяет и выдаёт предупреждение. `bin`, `obj`, `node_modules`, `.git` пропускаются.
- Находка — обычный `Finding`: `File`, `Line`, `Subject` — путь файла, `Key` без номера строки. Предлагаемый id — `TPL.integration-handler`, правила свода — `TPL.integration-handler.no-save`. Двоеточие в id нельзя: в `quality.ignore` оно отделяет маску объекта. Id утвердить у Влада.
- Находки добавляются в `QualityAnalyzer.Run` до применения уровней и исключений. Каталог `QualityRules.All` статический, а правила шаблонов динамические: проверить отчёт, SARIF и `analyze --rules`.
- CLI: `c4gen template check [имя]`, код выхода — по тем же правилам, что у `analyze`.

## v82. Свод правил (после v80)

- `forbid` и `require` ищут последовательность лексем, а не подстроку: пробелы и комментарии не мешают, текст внутри строк не считается.
- `in_part` ограничивает поиск свободным местом. Неизвестное имя места — ошибка скрипта.
- `check = function(f)`: в `f` имена, `f.parts.body`, `f.path`, `f.text`. Возврат строки — находка, `nil` — порядок.
- `type = "check"`: скрипт без шаблона, находки через `report(факт или место, сообщение)`.
- `use "имя"` подключает скрипт `type = "library"`; цикл — ошибка. `require` остаётся закрытым.
- `language { id = "python", comment = "#", strings = { '"', "'" }, indent = true }` добавляет профиль без новой версии c4gen.
- Функция Lua с ошибкой даёт предупреждение с файлом и строкой, остальные правила выполняются. Действует `rules.timeoutSeconds`.
- Новые функции описать в `RulesApi` и `RulesApiExamples`: из них строятся справка и `c4gen.d.lua`.

## v83. Создание файла (после v80)

- `c4gen template new integration-handler --event PaymentCreated --project Acme.History.Api`; `--dry-run` печатает путь и текст.
- Нет значения имени — ошибка со списком недостающих. Свободные места пустые, если в `template` не задано `parts = { body = "// TODO" }`. Строка из одного пустого места удаляется.
- **Пишет c4gen, а не Lua.** Только новый файл, только внутри папки профиля, только по явной команде. Существующий файл не перезаписывается, ключа `--force` нет. Проверить `..`, абсолютный путь и символическую ссылку.
- Созданный текст сразу проверяется движком v78; несоответствие — ошибка, файл не пишется.
- Для Desktop: `TemplateWriter` и команда worker `template` (`list`, `plan`, `write`), контракт — «Стык 2» в общем плане.

## Правила проекта

- Ядро не знает экосистем: слов `Wolverine`, `React` в `Core/Templates` быть не должно.
- Формат `c4gen.json` не менять. Для шаблонов новых полей не нужно.
- Новых зависимостей не добавлять. Пакеты — только через Central Package Management.
- Каждая версия — с тестами xUnit. Acme не ломать: особые случаи — на временной копии.
- Ловушки компилятора — в `CLAUDE.md`.
- Проверка: `pwsh ./check.ps1`. Нет SDK — запустить `.github/workflows/check.yml` на своей ветке. Не собиралось — так и написать.
- В конце версии: блок в `CHANGELOG.md`, строка в «Состоянии» бэклога, справка в `docs/rules`.
- Чужую ошибку не чинить молча: описать отдельно.

## Спросить у Влада

До v80: подходят ли id находок `TPL.<шаблон>.<правило>`?

Известное ограничение: запись `{{имя}}` совпадает с синтаксисом Vue и Angular. Для таких шаблонов другая запись понадобится позже, в эти версии она не входит.
