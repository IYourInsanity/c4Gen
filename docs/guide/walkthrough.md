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

<!-- demo:generate -->

![Контейнеры Acme в LikeC4](images/acme-containers.png)

## 3. Доказательство связи

Откуда взялась стрелка Payments → History? Спросим c4gen:

```powershell
c4gen explain Acme.Payments.Api $env:TEMP/acme
```

<!-- demo:explain -->

## 4. Ручная правка догадки

На чистом Acme догадок нет: все связи подтверждены точными признаками. Чтобы показать догадку, добавим в копию стенда синтетический адрес. Пусть Payments вызывает History по адресу `history-reader`, которого c4gen не знает:

```json
"ExternalHttp": {
  "Routes": {
    "History": { "Address": "http://history-reader:8080/api" }
  }
}
```

<!-- demo:inferred -->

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

<!-- demo:confirmed -->

## Итог

| Связь | Состояние | Почему |
|---|---|---|
| Payments → History, `async` | Подтверждённая | Событие публикуется в `CreatePaymentHandler.cs` и обрабатывается в History |
| InternalGateway → History, `proxy` | Подтверждённая | Хост `acme-history-api` совпал с сервисом History |
| Payments → History, `http`, до правки | Предположение `#inferred` | Хост `history-reader` неизвестен, адресат угадан по имени |
| Payments → History, `http`, после правки | Ручная правка | Адрес `*history-reader*` записан у сервиса в реестре |

Дальше: [как читать схему](reading.md) и [все ручные поправки](config.md#ручные-поправки).
