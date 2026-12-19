# c4gen в CI

В CI c4gen следит за двумя вещами: схема не отстала от кода, и в архитектуре не появилось новых нарушений.

| Команда | Код выхода | Когда падает |
|---|---|---|
| `c4gen check` | 3 | Модель в `docs/c4` устарела: нужно перегенерировать и закоммитить |
| `c4gen analyze` | 4 | Есть новые находки качества относительно базовой линии |
| `c4gen check-config` | 1 | `c4gen.json` не в формате или в нём битые ссылки |
| `c4gen rules test` | 1 | Правило упало или не выполнился `expect` |

Если `c4gen.json` не загружается, любая команда останавливается с ошибкой и путём к полю. Поэтому `check-config` удобно ставить первым шагом.

## Что закоммитить в целевом репозитории

- `c4gen.json` — общий конфиг команды.
- `docs/c4/` — сгенерированную модель вместе с `manual/`.
- `docs/c4/.c4gen/quality-baseline.json` — базовую линию качества, если вы используете `analyze`.

## Где взять c4gen в CI

Публичного пакета пока нет. Есть два способа:

1. **Собрать из исходников** в той же задаче: `dotnet build src/Tools.C4Gen.Cli -c Release` и вызывать `c4gen.dll` через `dotnet`.
2. **Положить пакет в свой фид.** `dotnet pack src/Tools.C4Gen.Cli -c Release -o nupkg` даёт пакет `Tools.C4Gen`. Опубликуйте его во внутренний NuGet-фид и ставьте как обычный dotnet tool:

```powershell
dotnet tool install --global Tools.C4Gen --add-source <ваш фид>
```

## GitHub Actions

Пример для репозитория, где c4gen собран в `c4gen-src` (его можно получить вторым `actions/checkout` с токеном доступа к исходникам c4gen):

```yaml
- uses: actions/setup-dotnet@v6
  with:
    dotnet-version: '10.0.x'
- name: c4gen
  shell: pwsh
  run: |
    dotnet build c4gen-src/src/Tools.C4Gen.Cli -c Release
    $c4gen = "c4gen-src/src/Tools.C4Gen.Cli/bin/Release/net10.0/c4gen.dll"
    dotnet $c4gen check .
    dotnet $c4gen analyze . -o c4gen-quality.sarif
```

## Azure DevOps

```yaml
- script: |
    dotnet tool install --global Tools.C4Gen --add-source $(C4GEN_FEED)
    c4gen check
    c4gen analyze -o $(Build.ArtifactStagingDirectory)/c4gen-quality.sarif
  displayName: Проверка C4-модели
```

SARIF понимают GitHub, GitLab и Azure DevOps.

## Если проверка упала

- **`check`, код 3.** Запустите `c4gen` (или F5 в Desktop), посмотрите `c4gen diff --from prev` и закоммитьте изменения `docs/c4`. Список изменившихся файлов `check` печатает сам.
- **`analyze`, код 4.** Исправьте находку или примите её осознанно: `quality.ignore` с причиной или `c4gen analyze --accept`, если меняется вся база.
- **`check-config`, код 1.** Команда показывает путь, строку и подсказку «было → станет» для каждого места.

## Кэш

Повторный запуск разбирает только изменившиеся проекты: кэш фактов лежит в `docs/c4/.c4gen/cache.json`. В CI можно кэшировать папку `docs/c4/.c4gen` между запусками. `--no-cache` разбирает всё заново.
