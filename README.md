# c4gen

**Архитектурная схема C4 из исходного кода.** c4gen читает солюшены .NET, конфиги сервисов, маршруты шлюзов, OpenAPI-спеки и React-фронты и строит модель [LikeC4](https://likec4.dev): системы, контейнеры и компоненты. У каждой связи есть доказательство — файл и строка, откуда она взялась.

![Внутренний контур демо-стенда Acme в LikeC4](docs/guide/images/acme-containers.png)

*Внутренний контур демо-стенда Acme: шлюзы YARP и Ocelot, событие PaymentCreated, база PostgreSQL, Keycloak и внешний партнёр. Схема построена командой `c4gen` без ручной правки и экспортирована LikeC4 1.62.0.*

## Что делает

- **Находит архитектуру в коде.** Сервисы, шлюзы, фронты, базы, брокеры, кэши и IdP, а между ними HTTP, gRPC, маршруты шлюзов, события и работу с ресурсами.
- **Показывает доказательства.** `c4gen explain Payments` перечисляет связи сервиса с `файл:строка`. Связь, угаданная по имени, помечена `#inferred` и вынесена в отчёт.
- **Даёт поправить догадки.** Реестр в `c4gen.json` закрепляет имена и адреса и задаёт связи, которых анализ не видит (`calls`), `manual/*.c4` добавляет то, чего нет в коде, а правила на Lua связывают факты по вашим соглашениям.
- **Держит схему актуальной.** `c4gen check` в CI падает, если модель отстала от кода, а `c4gen analyze` — если в архитектуре появились новые нарушения.

## Для кого

Для архитекторов и техлидов, у которых несколько солюшенов, общие библиотеки, шлюзы и фронты, а схему рисовать руками уже некогда. Конфиг необязателен: без него c4gen работает на соглашениях, а каждый источник только добавляет контекст.

## Быстрый старт

Нужен .NET 10 SDK. Готовых пакетов и релизов пока нет, c4gen собирается из исходников.

**CLI** (Windows, Linux, macOS):

```powershell
dotnet build src/Tools.C4Gen.Cli -c Release
Copy-Item tests/fixtures/Acme $env:TEMP/acme -Recurse
dotnet src/Tools.C4Gen.Cli/bin/Release/net10.0/c4gen.dll $env:TEMP/acme
```

Модель появится в `acme/docs/c4`, отчёт — в `acme/docs/c4/c4gen-report.md`. Открыть схему: `npx likec4 start $env:TEMP/acme/docs/c4`.

**Desktop** (Windows):

```powershell
dotnet build Tools.C4Gen.slnx -c Release
src/Tools.C4Gen.Desktop/bin/Release/net10.0-windows/c4gen-desktop.exe
```

«Открыть свой репозиторий» запускает мастер: что нашлось, раскладка по системам, спорные места, готовая схема.

Подробно — в [быстром старте](docs/guide/quick-start.md).

## Гайды

| | |
|---|---|
| [Быстрый старт](docs/guide/quick-start.md) | Сборка, первая модель на Acme, Desktop |
| [Сквозной пример](docs/guide/walkthrough.md) | Исходники → схема → доказательство → ручная правка → повторная генерация |
| [Как читать схему](docs/guide/reading.md) | Уровни, виды связей, `#inferred`, доказательства |
| [Конфигурация и ручные поправки](docs/guide/config.md) | `c4gen.json`, реестр элементов, `manual/` |
| [Правила на Lua](docs/guide/rules.md) | Свои связи по фактам анализаторов |
| [Качество и Sonar](docs/guide/quality.md) | Правила архитектуры, базовая линия, SARIF |
| [c4gen в CI](docs/guide/ci.md) | `check`, `analyze`, коды выхода |
| [Диагностика и ограничения](docs/guide/troubleshooting.md) | Почему модель не такая и что c4gen не умеет |

## Команды

| Команда | Что делает |
|---|---|
| `c4gen [папка]` | Генерирует модель в `docs/c4` и отчёт `c4gen-report.md` |
| `c4gen check` | Проверяет, что модель актуальна; код 3 — устарела |
| `c4gen explain <элемент>` | Связи элемента с доказательствами `файл:строка` |
| `c4gen init` / `scaffold` | Конфиг из найденного / предложение конфига |
| `c4gen elements [--new] [--apply]` | Реестр элементов против модели, «найдено N новых» |
| `c4gen check-config` | Все ошибки формата и ссылок в `c4gen.json` сразу |
| `c4gen diff --from prev` | Что изменилось с прошлого запуска |
| `c4gen analyze` / `sonar` | Качество архитектуры, уязвимые пакеты, проверка кода; код 4 — новые находки |
| `c4gen rules test` | Проверка правил проекта на Lua |
| `c4gen diagnose` | Обезличенный отчёт, если c4gen ошибся |

Общие параметры: `-c c4gen.json`, `-o docs/c4`, `--environment <имя>`, `--no-cache`, `-v`. Полный список — `c4gen help`.

## Разработка

| Проект | Что это |
|---|---|
| `src/Tools.C4Gen.Core` | Движок: загрузка, анализ .NET, сборка модели, вывод LikeC4, качество |
| `src/Tools.C4Gen.Cli` | Команды и `c4gen worker` для Desktop |
| `src/Tools.C4Gen.Desktop` | WPF, MaterialDesign, CommunityToolkit.Mvvm |
| `src/Tools.C4Gen.Protocol` | Протокол фрагментов анализаторов ([docs/protocol](docs/protocol/README.md)) |
| `src/Tools.C4Gen.Analyzer.*` | Анализаторы .NET, Node.js и Factorio |
| `tests/` | xUnit, визуальные проверки Desktop, фикстуры Acme, NodeApps, Factorio |

Сборка и все тесты одной командой: `pwsh ./check.ps1`. Ошибки и упавшие тесты попадают в `check.log`. Как работать с ветками, PR и Windows CI — [docs/git.md](docs/git.md). Правила разработки — [CLAUDE.md](CLAUDE.md), задачи — [docs/backlog.md](docs/backlog.md), история — [CHANGELOG.md](CHANGELOG.md).
