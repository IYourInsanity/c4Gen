# Сквозной пример на Acme

Этот пример проходит весь путь: исходники Acme → схема LikeC4 → доказательство связи до файла и строки → ручная правка догадки → повторная генерация. Всё ниже воспроизводится скриптом `site/demo/acme-demo.ps1` на временной копии стенда. Сама фикстура не меняется.

## 1. Исходники

Acme — искусственный репозиторий из `tests/fixtures/Acme`. В нём нет реального кода, только то, по чему c4gen узнаёт архитектуру:

| Файл | Что в нём | Что из этого получится |
|---|---|---|
| `Acme.Internal.slnx`, `Acme.External.slnx` | Два солюшена | Две системы: внутренний и внешний контур |
| `Acme.InternalGateway/appsettings.json` | YARP: маршрут `/api/history/**` в кластер с адресом `http://acme-history-api:8080` | Шлюз → History, `proxy` |
| `Acme.ExternalGateway/ocelot.json` | Ocelot: `/api/payments/**`, `ServiceName: payments` | Шлюз → Payments, `proxy` |
| `CreatePaymentHandler.cs` | `bus.PublishAsync(new PaymentCreated(...))` | Payments → History, `async` |
| `PaymentCreatedHandler.cs` | `Handle(PaymentCreated message)` | Обработчик события в History |
| `PaymentsDbContext.cs`, пакет Npgsql | DbContext и драйвер PostgreSQL | База Payments, `uses` |
| `Acme.Payments.Api/appsettings.json` | Секция `ExternalHttp:Routes` с адресом партнёра и Keycloak | Внешний скоринг, `http`, и Keycloak, `uses` |
| `frontend/acme-portal` | React, `keycloak-js`, каталог `endpoints.ts` | Фронт → внешний шлюз, `http` |
| `c4gen.json` | Источники, системы, две записи реестра, актор | Названия систем, внешний скоринг, клиент |

## 2. Схема

```powershell
Copy-Item tests/fixtures/Acme $env:TEMP/acme -Recurse
c4gen $env:TEMP/acme
```

Вывод (пути сокращены):

```text
Конфиг:    acme/c4gen.json
Окружение: без приоритета
Кэш:       0 из кэша, 6 разобрано
Источники: .csproj 6, C#-файлы 8, OpenAPI-спеки 1, c4gen.json 1, интеграционные события 1, конфиги (appsettings и др.) 3, маршруты шлюзов 2, солюшены 2
Изменено файлов: 15
Модель:    систем 2, контейнеров 5, компонентов 3, связей 13
Шлюзы:     маршрутов 2, не сопоставлено 0
Внимание:  1 пунктов требуют разметки — см. c4gen-report.md
```

В `docs/c4` появились файлы LikeC4 по солюшенам и уровням, общий ландшафт и отчёт. Единственный пункт «Требует внимания» в отчёте — путь фронта `/api/reports/monthly`, для которого нет ни маршрута шлюза, ни спеки. На Acme он оставлен намеренно. Догадок (`#inferred`) на чистом стенде нет.

Так выглядит вид внутреннего контура в LikeC4 (`npx likec4 start acme/docs/c4`):

![Внутренний контур Acme в LikeC4](images/acme-containers.png)

Пунктир — маршруты шлюзов (`proxy`), коричневый штрих — событие (`async`), серые линии — работа с ресурсами (`uses`).

## 3. Доказательство связи

Откуда взялась стрелка Payments → History? Спросим c4gen:

```powershell
c4gen explain Acme.Payments.Api $env:TEMP/acme
```

```text
internal.payments  [container] Payments
  технология: ASP.NET Core (net10.0)
  project: Acme.Payments.Api
  solutions: Acme.Internal, Acme.External

  исходящие (5):
    -[depends]-> shared_libs.shared_contracts  «зависит от»
        • src/Services/Payments/Acme.Payments.Application/Acme.Payments.Application.csproj — ProjectReference Acme.Shared.Contracts
    -[async]-> internal.history  «PaymentCreated»
        • src/Services/History/Acme.History.Api/PaymentCreatedHandler.cs:7 — обрабатывает PaymentCreated
        • src/Services/Payments/Acme.Payments.Application/Features/CreatePayment/CreatePaymentHandler.cs:13 — публикует PaymentCreated
    -[http]-> scoring  «Scoring, Скоринг партнёра»
        • src/Services/Payments/Acme.Payments.Api/appsettings.json — секция ExternalHttp:Routes:Scoring:Address = https://scoring.partner.example/api
    -[uses]-> internal.payments_db  «читает/пишет»
        • src/Services/Payments/Acme.Payments.Application/Acme.Payments.Application.csproj — пакет Npgsql.EntityFrameworkCore.PostgreSQL
        • src/Services/Payments/Acme.Payments.Application/PaymentsDbContext.cs:5 — DbContext PaymentsDbContext
    -[uses]-> keycloak  «получение токена»
        • src/Services/Payments/Acme.Payments.Api/appsettings.json — ExternalHttp:Routes:Scoring:Security:IdentityProviderAddress

  входящие (1):
    -[proxy]-> external.external_gateway  «/api/payments/**»
        • src/Gateways/Acme.ExternalGateway/ocelot.json — маршрут /api/payments/{everything} (кластер payments)
```

Стрелка `async` к History держится на двух местах: `CreatePaymentHandler.cs`, строка 13, публикует `PaymentCreated`, а `PaymentCreatedHandler.cs`, строка 7, его обрабатывает. Это подтверждённая связь. Внешний скоринг найден по записи реестра `scoring` в `c4gen.json`, поэтому в доказательстве указана сработавшая секция. Вывод сокращён: метаданные элемента и компонент Api опущены.

Шлюз объясняет ещё и свои маршруты:

```text
$ c4gen explain InternalGateway
internal.internal_gateway  [container] InternalGateway
  Шлюз: файлов 1, маршрутов из кода 0, всего 1
    src/Gateways/Acme.InternalGateway/appsettings.json · ReverseProxy · маршрутов 1, кластеров 1
    history-route /api/history → internal.history [host] · http://acme-history-api:8080/

  исходящие (1):
    -[proxy]-> internal.history  «/api/history/**»
        • src/Gateways/Acme.InternalGateway/appsettings.json — маршрут history-route (хост acme-history-api)
```

`[host]` означает, что цель найдена по точному хосту: `acme-history-api` → History.

## 4. Ручная правка догадки

На чистом Acme догадок нет: все связи подтверждены точными признаками. Чтобы показать догадку, добавим в копию стенда синтетический адрес. Пусть Payments вызывает History по адресу `history-reader`, которого c4gen не знает:

```json
"ExternalHttp": {
  "Routes": {
    "History": { "Address": "http://history-reader:8080/api" }
  }
}
```

После генерации у Payments появилась новая стрелка, и она помечена как догадка:

```text
$ c4gen explain Acme.Payments.Api
    -[http]-> internal.history  «History»  #inferred
        • src/Services/Payments/Acme.Payments.Api/appsettings.json — ExternalHttp:Routes:History:Address = http://history-reader:8080/api
```

Хост `history-reader` не совпал ни с одним сервисом, поэтому c4gen угадал адресат по имени маршрута `History`. В отчёте связь попала в отдельный раздел с подсказкой, как её подтвердить:

```text
## Связи по догадке (1)

| Откуда | Куда | Вид | Основание |
|---|---|---|---|
| `internal.payments` | `internal.history` | http | src/Services/Payments/Acme.Payments.Api/appsettings.json — ExternalHttp:Routes:History:Address = http://history-reader:8080/api |
```

Мы знаем, что `history-reader` — это сервис History. Скажем об этом c4gen записью в реестре `c4gen.json`: способ `section` описывает адрес, под которым сервис вызывают другие.

```json
"elements": [
  { "type": "service", "id": "history",
    "find": [ { "by": "project", "value": "Acme.History.Api" },
              { "by": "section", "path": "**", "value": "*history-reader*" } ] }
]
```

В Desktop то же делает кнопка «Подтвердить» в разделе «Проблемы». Правка попадает в полосу несохранённого внизу окна, а F5 сохраняет её и перегенерирует модель.

## 5. Повторная генерация

```powershell
c4gen $env:TEMP/acme
c4gen explain Acme.Payments.Api $env:TEMP/acme
c4gen diff $env:TEMP/acme --from prev
```

Связь осталась, но пометка `#inferred` ушла, а к доказательствам добавилась сработавшая запись реестра:

```text
    -[http]-> internal.history  «History»
        • src/Services/Payments/Acme.Payments.Api/appsettings.json — ExternalHttp:Routes:History:Address = http://history-reader:8080/api
        • src/Services/Payments/Acme.Payments.Api/appsettings.json — секция ExternalHttp:Routes:History:Address = http://history-reader:8080/api
```

`diff` показывает переход явно:

```text
## Изменения C4-модели: 20261219-091307 → 20261219-091311

### Связи

- 🔄 `internal.payments` -[http]-> `internal.history` «History» — подтверждено (было #inferred)

### Файлы модели

- `Acme.Internal/2-containers/model.c4` +1 −2
- `_spec/spec.c4` +0 −1
```

`c4gen check` после этого отвечает «LikeC4-модель актуальна» с кодом 0: всё взято из кэша, модель совпадает с кодом и конфигом.

## Итог

| Связь | Состояние | Почему |
|---|---|---|
| Payments → History, `async` | Подтверждённая | Событие публикуется в `CreatePaymentHandler.cs` и обрабатывается в History |
| InternalGateway → History, `proxy` | Подтверждённая | Хост `acme-history-api` совпал с сервисом History |
| Payments → History, `http`, до правки | Предположение `#inferred` | Хост `history-reader` неизвестен, адресат угадан по имени |
| Payments → History, `http`, после правки | Подтверждённая ручной правкой | Адрес `*history-reader*` записан у сервиса в реестре |

Дальше: [как читать схему](reading.md) и [все ручные поправки](config.md#ручные-поправки).
