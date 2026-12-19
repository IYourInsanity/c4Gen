# Сайт c4gen

Статический сайт для GitHub Pages. Главная (`src/home.html`) объясняет, что делает c4gen, и показывает демо на Acme. Страницы гайдов собираются из тех же файлов `docs/guide/*.md`, на которые ссылается README, поэтому второго комплекта документации нет.

## Собрать и открыть локально

Нужен только Node.js 20+, зависимостей нет.

```powershell
node site/build.mjs                  # → site/dist
node site/check.mjs                  # ссылки, якоря, картинки, состав, 404 — как на Pages в /c4gen-site/
node site/check.mjs --serve          # открыть http://localhost:4173/c4gen-site/
```

`site/dist` не коммитится.

## Что попадает в сборку

Только то, что перечислено в `site/site.json`:

- `pages` — страницы гайдов: исходный Markdown, адрес и подпись в меню;
- `assets` — стили и картинки;
- `aliases` — куда ведут ссылки на другие отобранные файлы (оглавление `docs/guide/README.md` → главная).

Ссылка из гайда на файл, которого нет в списке, становится обычным текстом, а `build.mjs` пишет предупреждение. Так бэклог, планы, исходники, рабочие конфиги, логи и диагностические архивы не попадают на сайт даже по ссылке. `check.mjs` дополнительно падает на лишних файлах в сборке и на строках, похожих на внутреннее: пути `docs/backlog`, `docs/plans`, `CLAUDE.md`, `check.log`, локальные пути пользователя и адреса почты.

Чтобы добавить страницу или картинку, допишите её в `site.json` и пересоберите.

## Демо и картинки

Картинки Acme в `docs/guide/images` построены скриптом `site/demo/acme-demo.ps1` на временной копии `tests/fixtures/Acme`. Скрипт выполняет быстрый старт, `explain`, сквозной пример с синтетической догадкой и, с ключом `-Png`, экспорт схем LikeC4. Тот же скрипт запускает workflow `.github/workflows/docs-demo.yml`.

```powershell
pwsh ./site/demo/acme-demo.ps1 -Png -Out ./artifacts/demo
```

## Публикация в отдельном репозитории c4gen-site

Основной репозиторий остаётся приватным, публикуется только содержимое `site/dist`.

1. Создайте публичный репозиторий `c4gen-site` (пустой, без README).
2. Соберите и проверьте сайт: `node site/build.mjs` и `node site/check.mjs`.
3. Опубликуйте содержимое `site/dist` в ветку `main` репозитория `c4gen-site`:

   ```powershell
   cd site/dist
   git init -b main
   git add --all
   git commit -m "c4gen site <SHA исходников>"
   git remote add origin https://github.com/<владелец>/c4gen-site.git
   git push -u origin main
   ```

4. В `c4gen-site` откройте Settings → Pages → Build and deployment: Source — Deploy from a branch, Branch — `main`, папка `/ (root)`.
5. Сайт откроется по адресу `https://<владелец>.github.io/c4gen-site/`. Файл `.nojekyll` в сборке отключает обработку Jekyll, `404.html` с `<base href="/c4gen-site/">` отвечает на неизвестные адреса.

Если сайт будет жить по другому адресу (свой домен или другое имя репозитория), поменяйте `basePath` в `site.json`. Он нужен только для `404.html` и проверки, остальные ссылки относительные.

Лицензию для публичного репозитория выбирает владелец. До её выбора тексты сайта формально остаются под авторским правом без разрешения на переиспользование.
