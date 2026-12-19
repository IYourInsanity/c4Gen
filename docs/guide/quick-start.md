# Быстрый старт на Acme

За десять минут вы соберёте c4gen, построите модель для демо-стенда Acme и откроете её в LikeC4 или в Desktop. Acme — небольшой искусственный репозиторий из состава c4gen: два солюшена, два шлюза, событие, база и React-фронт.

## Что понадобится

| Что | Зачем |
|---|---|
| .NET 10 SDK | Сборка c4gen и чтение .NET-проектов через MSBuild |
| PowerShell 7 | Команды ниже и `check.ps1`; в bash работают те же команды `dotnet` |
| Windows 10/11 | Только для Desktop. CLI работает на Windows, Linux и macOS |
| Node.js 20+ | Только для просмотра схемы: вкладка «Схема» в Desktop или `npx likec4` |

> Готовых пакетов и релизов c4gen пока нет. Ниже — сборка из исходников. Доступ к исходному репозиторию выдаёт его владелец.

## CLI

Соберите CLI из корня репозитория:

```powershell
dotnet build src/Tools.C4Gen.Cli -c Release
```

Скопируйте стенд во временную папку, чтобы не трогать фикстуру тестов:

```powershell
Copy-Item tests/fixtures/Acme $env:TEMP/acme -Recurse     # bash: cp -r tests/fixtures/Acme /tmp/acme
```

Запустите генерацию. `c4gen.dll` лежит в папке сборки; рядом с ним в `analyzers/` лежат анализаторы .NET, Node.js и Factorio.

```powershell
dotnet src/Tools.C4Gen.Cli/bin/Release/net10.0/c4gen.dll $env:TEMP/acme
```

Дальше в гайдах команда записывается коротко — `c4gen`. Чтобы так и вызывать её, заведите функцию в PowerShell:

```powershell
function c4gen { dotnet "$PWD/src/Tools.C4Gen.Cli/bin/Release/net10.0/c4gen.dll" @args }
```

Что появилось в `acme/docs/c4`:

```text
docs/c4/
  _spec/spec.c4                    виды элементов и связей, теги
  _landscape/                      системы, акторы, внешние системы, ресурсы
  <солюшен>/1-context/views.c4     контекст
  <солюшен>/2-containers/model.c4  контейнеры и связи уровня 2
  <солюшен>/3-components/<сервис>.c4
  c4gen-report.md                  что требует внимания
  .c4gen/                          кэш, снимки, служебные файлы
```

Проверьте, что модель актуальна, и посмотрите доказательства связей сервиса Payments:

```powershell
c4gen check $env:TEMP/acme                         # 0 — актуальна, 3 — устарела
c4gen explain Acme.Payments.Api $env:TEMP/acme
```

Откройте схему в LikeC4 — это внешний инструмент, ему нужен Node.js:

```powershell
npx likec4 start $env:TEMP/acme/docs/c4
```

### Установить как dotnet tool

CLI собирается пакетом `Tools.C4Gen` (`PackAsTool`). Публичного фида нет, поэтому пакет собирается локально:

```powershell
dotnet pack src/Tools.C4Gen.Cli -c Release -o artifacts/nupkg
dotnet tool install --global Tools.C4Gen --add-source artifacts/nupkg
c4gen --help
```

## Desktop (Windows)

Desktop — окно WPF поверх того же движка. Анализ выполняет отдельный процесс `c4gen worker`, сборка CLI копируется к приложению сама.

```powershell
dotnet build Tools.C4Gen.slnx -c Release
src/Tools.C4Gen.Desktop/bin/Release/net10.0-windows/c4gen-desktop.exe
```

1. На приветствии нажмите «Открыть свой репозиторий» и выберите копию Acme.
2. Мастер покажет, что нашлось. Ничего не записывается до последнего шага.
3. Разложите солюшены по системам и ответьте на спорные места.
4. Нажмите «Открыть схему». Для вкладки «Схема» c4gen один раз поставит LikeC4 в `%AppData%\c4gen\likec4`.

Клавиши: F5 — генерация, Shift+F5 — проверка актуальности, F1 — справка, Ctrl+S — сохранить всё несохранённое.

## Свой репозиторий

```powershell
c4gen init C:/src/my-repo      # c4gen.json из найденного и c4gen.schema.json
c4gen C:/src/my-repo           # модель в C:/src/my-repo/docs/c4
```

Конфиг необязателен: без него c4gen работает на соглашениях. `init` только записывает найденное явно, чтобы его было удобно править.

## Дальше

- [Сквозной пример](walkthrough.md): от исходников Acme до ручной правки догадки.
- [Как читать схему и доказательства](reading.md).
- [Конфигурация и ручные поправки](config.md).
