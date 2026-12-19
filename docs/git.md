# Git, pull request и Windows CI

## Ветки

`main` — единственная долгоживущая ветка. Каждая согласованная задача — своя ветка от свежего `main`:

```powershell
git switch main
git pull
git switch -c v73-environment        # задача бэклога: vNN-тема; документация — docs/тема
```

Запишите исходный SHA (`git rev-parse HEAD`) в бэклог или описание PR: по нему видно, от какого состояния начата работа. Параллельные ветки от одного `main` правят общие файлы (`MainWindow.xaml`, `Theme.xaml`, навигацию) минимально, чтобы слияние было простым. Если `main` ушёл вперёд, влейте его в свою ветку (`git merge origin/main`) и прогоните проверку заново.

## Проверка перед PR

На Windows с .NET 10 SDK и PowerShell 7 из корня репозитория:

```powershell
pwsh ./check.ps1                     # сборка и все тесты; в check.log — только ошибки и упавшие тесты
pwsh ./check.ps1 -Filter RegistryTests
dotnet run --no-build --project tests/Tools.C4Gen.VisualChecks   # снимки Desktop на Acme в artifacts/desktop
```

Выбор SDK ограничен веткой 10.0 в `global.json`. Desktop (WPF) собирается только на Windows.

## Pull request

1. Отправьте ветку: `git push -u origin <ветка>`.
2. Откройте PR в `main`. В описании — что сделано, исходный SHA, ссылка на запуск CI и что проверить вручную.
3. Дождитесь зелёного **c4gen → Windows / .NET 10**.
4. Владелец проверяет и сливает PR сам.

## Windows CI

Workflow `.github/workflows/check.yml`, задание **Windows / .NET 10**:

| Когда запускается | Что делает |
|---|---|
| Push в `main`, открытие и обновление PR в `main`, вручную (Run workflow) | `./check.ps1`, затем визуальные проверки Desktop на Acme |

Артефакты хранятся 7 дней:

- `c4gen-check` — `check.log`;
- `c4gen-desktop` — галерея снимков Desktop (`index.html`) и диагностика привязок. Что проверяется, описано в [desktop-checks.md](desktop-checks.md).

Если проверка остановилась до запуска скрипта, смотрите журнал шага. Строки `binding: …` в журнале VisualChecks — ошибки привязок WPF. Ручной запуск на ветке без PR: Actions → c4gen → Run workflow → выбрать ветку.

Workflow `.github/workflows/docs-demo.yml` запускается только вручную (Actions → docs-demo → Run workflow) и прогоняет демо на Acme для документации и сайта: быстрый старт, сквозной пример, PNG схем и сборку сайта (см. [site/README.md](../site/README.md)).

## Историческая справка: первый снимок v59

До переезда в GitHub версии передавались архивами `c4gen-vNN.zip`. Репозиторий начат с исходного снимка v59 (изменения v57–v59) без истории Git: ZIP распаковали в новую папку, сделали первый коммит в `main` и проверили его в GitHub Actions (587 из 587 тестов). Правила про архивы в `PROMPT.md` относятся к работе в чате без доступа к репозиторию.
