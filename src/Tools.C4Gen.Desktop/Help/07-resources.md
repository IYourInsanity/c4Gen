# Ресурсы в реестре элементов

Всё, что вне сервиса: базы, кэши, брокеры, IdP, хранилища и внешние системы — записи реестра «Элементы» с типом `resource` или `external` (общие поля реестра — в теме «Элементы»). Акторы — отдельный раздел «Акторы».

Встроенный каталог (PostgreSQL, MS SQL, Redis, Kafka, RabbitMQ, Elasticsearch, Keycloak, MinIO, S3…) работает и без записей. Чтобы поправить встроенный ресурс или выключить его, добавьте запись с его id (`postgres`, `redis`, `keycloak`…) — «Найдено N новых» предлагает такие записи сама. Запись с id встроенного ресурса заменяет его поля, а её способы поиска — его признаки.

Поля:

- `kind` — вид из справочника «Виды ресурсов» (вкладка «Справочники»): `database`, `cache`, `queue`, `search`, `storage`, `identity`, `external` или свой. У `type: external` вид можно не писать.
- `enabled` — выключенный ресурс узнаётся, но на схему не попадает вместе со связями. Так убираются Loki, Grafana, Seq и прочее, что не нужно на схеме (раньше — «Исключения»).
- `find` — способы поиска:

| Способ | Поля | Пример |
|---|---|---|
| `package` | `value` — пакет NuGet или npm; `deep` — искать и в подключённых проектах | `Npgsql*`, `StackExchange.Redis`, `npm:ioredis` |
| `code` | `value` — фрагмент кода, маски `*` и `?`; `deep` — искать и в подключённых библиотеках | `AddKeycloakWebApi(`, `UseNpgsql(*Payments*)`, `IScoringClient` |
| `section` | `path` — путь в конфиге; `value` — маска значения (по желанию) | `Configuration:Routes:*:Host` = `*keycloak.kuber*`; `Redis*` |

**Глубина (`deep`).** Без неё пакет и код ищутся только в проекте сервиса. С ней — и во всех проектах, которые он подключает (транзитивно, включая общие библиотеки): трёхслойка, где регистрация `AddKeycloakWebApi(` лежит в `X.Infrastructure`, находится только с `deep: true`.

**Фрагмент кода.** Ищется текстом по файлам `.cs` (кроме сгенерированных): `*` — любые символы в пределах строки, `?` — один символ, пробел во фрагменте — любые пробелы в коде или ни одного. Он же сверяется с именем HTTP-клиента вызова: `IScoringClient` находит клиента `ScoringClient`.

**Секция.** Путь через `:`: `*` — один уровень (имя или индекс массива), `**` — любая глубина. Без `value` — секция есть в конфиге (`Redis*` находит и `Redis:Host`). С `value` — значение листа под этим путём подходит под маску; в факты и кэш попадает только такое значение, остальное содержимое конфигов (пароли) — нет. Ищется во всех файлах `configFiles`, включая `ConnectionStrings`. Адрес из вызова (URL в конфиге, кластер шлюза) сверяется с `value` и с `path`, если путь вызова известен.

Способы `address`, `route`, `image` и `type` убраны в v46 — загрузка конфига с ними останавливается с подсказкой: адрес → `section` (`"path": "**", "value": "*redis:6379*"`), имя клиента и тип → `code`.

- `boundary` — `internal` или `external` (за границей системы, видно на уровне 1; до v39 — `owner`); `scope` — `shared` или `perService` (у каждого сервиса своя копия, по умолчанию для баз); `title`, `technology`, `description`, `tags`.

## Пример

```
"elements": [
  { "type": "resource", "id": "redis", "kind": "cache", "title": "Redis",
    "find": [ { "by": "section", "path": "Redis:*", "value": "cache-*:6379" }, { "by": "package", "value": "StackExchange.Redis", "deep": true } ] },
  { "type": "resource", "id": "sso", "kind": "identity", "title": "Keycloak",
    "find": [ { "by": "section", "path": "Configuration:Routes:*:Host", "value": "*keycloak.kuber*" },
              { "by": "code", "value": "AddKeycloakWebApi(", "deep": true } ] },
  { "type": "external", "id": "scoring", "title": "Скоринг партнёра",
    "find": [ { "by": "section", "path": "ExternalHttp:Routes:*:Address", "value": "*scoring.partner.example*" } ] },
  { "type": "external", "id": "loki", "enabled": false, "find": [ { "by": "section", "path": "**", "value": "*loki*" } ] }
]
```

Раздела `resources` нет: ресурсы — записи реестра «Элементы».
