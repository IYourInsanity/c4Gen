# Acme: что сделает оркестратор с двумя фрагментами

| Требует | Ключ | Кто предоставляет | Связь |
|---|---|---|---|
| acme-portal | `POST /api/payments/create` | ExternalGateway (`* /api/payments/**`, via Payments) | acme-portal → ExternalGateway, `http` |
| acme-portal | `GET /api/payments/{}` | ExternalGateway | та же связь, второй вызов в доказательствах |
| acme-portal | `GET /api/reports/monthly` | — | находка API001 «Фронт вызывает несуществующий метод» |
| acme-portal | `* /api/history/**` | InternalGateway (via History) | acme-portal → InternalGateway, `http`; если маршрут есть у шлюза системы фронта — через него (то же правило выбора шлюза, что в v2) |
| History | `PaymentCreated` (message.topic) | Payments | Payments → History, `async` (направление provider-to-requirer) |

Ресурсы: пакет `Npgsql.EntityFrameworkCore.PostgreSQL` → ресурс каталога `postgresql` (perService → база `payments_db`), `WolverineFx.Kafka` → `kafka`, URL `scoring.partner.example` → ресурс `scoring` из `c4gen.json`, `keycloak.acme.local` → `keycloak`.

Общие правила оркестратора работают по смыслу связей: `http` и `remote` — sync (циклы, цепочки), `db` и `patches` — data (общие данные), `proxy` отделяет шлюзы. Правила dotnet (ARCH004, MSG001) пришли готовыми находками.

Результат должен совпасть с нынешним выводом c4gen v2 на стенде Acme — это критерий приёмки разделения.
