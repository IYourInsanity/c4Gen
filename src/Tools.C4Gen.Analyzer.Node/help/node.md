# Node.js: фронты и сервисы

Анализатор находит экосистему по `package.json` в папке профиля (до трёх уровней вглубь, без `node_modules`). Он **берёт фронты на себя**: пока он включён, анализатор .NET фронты по `package.json` и `.esproj` больше не ищет — приложение не попадёт на схему дважды.

## Что становится чем

| package.json | На схеме |
|---|---|
| React, Vue, Angular, Svelte, SolidJS, Preact в `dependencies` (или с бандлером: Vite, CRA, Angular CLI, webpack) | контейнер **spa**, тег `frontend` |
| Next.js, Nuxt, Remix, SvelteKit, Astro | контейнер **ssr**, тег `frontend` |
| React Native, Expo | контейнер **mobile**, тег `frontend` |
| Express, Fastify, NestJS, Koa, Hono, Apollo Server | контейнер **node-service** |
| библиотека рабочей области, UI-кит (фреймворк только в `peerDependencies`, есть `main`/`exports`) | единица без элемента |
| `keycloakify` | пропускается: тема Keycloak — часть IdP |

Заголовок контейнера — имя папки (`frontend/acme-portal` → `acme-portal`), id — `node:<папка>`.

## Вызовы бэкенда

Каждый найденный вызов — требование `http.route` («`POST /api/payments/create`»). Оркестратор ищет, кто его предоставляет:

- **шлюз** .NET (маршруты Ocelot/YARP: `* /api/payments/**`, за ним — сервис) — связь «фронт → шлюз», подпись — сервис;
- **сервис** со спекой OpenAPI — связь через шлюз **своей системы**, если тот пропускает этот сервис, иначе напрямую (тогда сработает API002 «обход шлюза»);
- **Node-сервис** с таким маршрутом.

Вызов без пары — находка **API001** «фронт вызывает несуществующий метод», как и раньше.

Откуда берутся вызовы:

- **каталог endpoints** (`endpointFiles`, по умолчанию `**/endpoints*.ts`, `src/api/**/*.ts`): каждый строковый литерал, похожий на путь API; `${API}/x/${id}` → `/x/{}`; имя — ключ свойства (`createPayment`). Путь без ведущего `/` (`'policy/list'` под `baseURL` клиента) — слабый вызов: сопоставится с операцией сервиса, даже если перед ней `/api` или `/api/v1`. Если каталог ничего не дал, его строки проверяются как обычные строки кода;
- **код** (`scanCode`): `fetch`, `$fetch`, `useFetch`, `ky`, `axios(…)`, `axios.get/post/…`, `this.http.get<T>(…)` (Angular) и любые клиенты из `clients` (`*api`, `*client`…) — метод из вызова или `method:`; ссылка `endpoints.createPayment` берёт путь из каталога;
- **клиенты по OpenAPI** (`apiClientConfigs`): orval, openapi-ts, openapi-generator (`openapitools.json`), NSwag, Kiota, `openapi-typescript`/`openapi-generator-cli -i` в scripts. Локальная копия спеки — каждый её метод становится вызовом (спеку по адресу анализатор не скачивает).

Абсолютные адреса в коде (`https://scoring.partner.example/…`) сопоставляются с ресурсами и внешними системами реестра «Элементы» (способ поиска section с маской значения, например `"path": "**", "value": "*scoring.partner.example*"`).

## Node-сервисы

Маршруты — то, что сервис предоставляет: `app.get('/x')`, `router.post(…)`, `fastify.route({ method, url })`, префиксы `app.use('/api', router)`, `register(plugin, { prefix })`, `app.route('/users', users)` (и для импортированных модулей), NestJS — `@Controller('users')` + `@Get(':id')` и `setGlobalPrefix`. Так фронт находит свой BFF, а .NET-сервис — Node-сервис.

## Ресурсы

Пакеты приложения и библиотек рабочей области, которые оно подключает, сопоставляются с каталогом ресурсов c4gen: `keycloak-js` → Keycloak («вход пользователя»), `pg` → PostgreSQL, `ioredis` → Redis, `kafkajs` → Kafka, `@elastic/elasticsearch` → Elasticsearch… Пакет, которого нет в каталоге, — просто зависимость.

## Размещение по системам

- `systems[].frontends` — маска папки или пути фронта (`acme-portal`, `frontend/*`);
- `systems[].solutions` — солюшен, где фронт подключён как `.esproj`, или имя рабочей области (корневой `package.json` с `workspaces`);
- `systems[].elements` — `node:*`, `node:acme-portal`;
- `elements["acme-portal"]` (папка, путь или `node:<id>`) — заголовок, система, теги, `kind: ignore`.

Фронт в системе бэка попадает в солюшены этой системы — он виден на её схеме уровня 2.

## Настройки

```jsonc
"analyzers": {
  "node": { "settings": { "paths": ["frontend/*"], "exclude": ["**/examples/**"], "services": true } }
}
```

`paths`, `exclude`, `endpointFiles`, `scanCode`, `clients`, `apiClientConfigs`, `services` — см. форму в разделе «Анализаторы». Старые `sources.frontend.paths` и `sources.frontend.endpointFiles` подхватываются, если здесь они не заданы (предупреждение подскажет перенести).

## Правила

| Правило | Что значит |
|---|---|
| NODE001 | адрес бэкенда записан в коде фронта |
| NODE002 | у приложения нет lock-файла |
| NODE003 | lock-файлы разных менеджеров в одной папке |
| NODE004 | секрет в переменной `VITE_`/`REACT_APP_`/`NEXT_PUBLIC_`… — попадёт в код страницы |
| NODE005 | разные мажорные версии пакета в одной рабочей области |

Анализ без исполнения и сборки: вызовы через переменные, циклы и обёртки, которые не похожи на клиента, не видны — добавьте каталог endpoints или спеку.
