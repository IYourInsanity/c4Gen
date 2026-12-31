// Каркас макета: заголовок страницы, окно (верхняя панель, левая навигация), метки проблем.
// Страница: <body data-tab="settings" data-title="…" data-ver="сейчас">, внутри <template id="main"> — содержимое
// правой части окна; data-rail="grouped" — навигация по группам (предложение); data-mark="N" на элементе — метка N.
(function () {
  const PAGES = [
    ["index.html", "Оглавление"],
    ["01-shell-result.html", "Окно и «Результат»"],
    ["02-settings-elements.html", "Настройки › Элементы"],
    ["03-settings-actors.html", "Настройки › Акторы"],
    ["04-problems.html", "Проблемы"],
    ["05-registry-news.html", "Найдено N новых"],
    ["06-schema.html", "Схема"],
    ["07-wizard.html", "Мастер профиля"],
    ["10-link-check.html", "v46 · Проверка ссылок"],
    ["11-worked-found.html", "v46 · Сработало / не нашло"],
    ["12-save-jsonc.html", "v47 · Точечное сохранение"],
    ["13-catalogs.html", "v69 · Справочники"],
    ["14-views.html", "v68 · Схемы"],
    ["15-environment.html", "v50 · Окружение в профиле"],
    ["16-shell-grouped.html", "Предложение: навигация по группам"],
    ["17-schema-tree.html", "Схема: дерево видов"],
    ["18-find-card.html", "«Найти по»: способы v46"],
    ["20-analyzers.html", "Анализаторы"],
    ["21-analyzers-new.html", "Анализаторы — предложение"],
    ["22-rules.html", "Правила"],
    ["23-rules-new.html", "Правила — предложение"],
    ["24-quality.html", "Качество"],
    ["25-quality-new.html", "Качество — предложение"],
    ["26-card-polish.html", "Реестр и акторы"],
    ["27-sources.html", "Источники и результаты обнаружения"],
    ["28-registry.html", "Системы, элементы и акторы"],
    ["29-summary.html", "Сводка модели"],
    ["30-element-links.html", "v74 · Связи у всех элементов"],
    ["31-rules-tree.html", "Правила: дерево и метаданные"],
    ["32-script-output.html", "Скрипты · Вывод"],
  ];

  const RAIL = [
    ["profile", "▣", "Профиль"], ["settings", "⚙", "Настройки"], ["catalogs", "☰", "Справочники"],
    ["result", "▤", "Результат"], ["schema", "◉", "Схема"], ["changes", "⑂", "Изменения"],
    ["problems", "⚠", "Проблемы", "badge"], ["quality", "⛨", "Качество"], ["analyzers", "✣", "Анализаторы"],
    ["rules", "ƒ", "Правила"], ["relations", "↗", "Связи"], ["elements", "◇", "Элементы"], ["log", "≣", "Журнал"],
  ];
  const RAIL_GROUPED = [
    ["g", "Настроить"], ["profile", "▣", "Профиль"], ["settings", "⚙", "Настройки"], ["catalogs", "☰", "Справочники"],
    ["rules", "ƒ", "Правила"], ["analyzers", "✣", "Анализаторы"],
    ["g", "Смотреть"], ["schema", "◉", "Схема"], ["model", "◇", "Модель"], ["changes", "⑂", "Изменения"],
    ["g", "Чинить"], ["problems", "⚠", "Проблемы", "badge"], ["quality", "⛨", "Качество"], ["log", "≣", "Журнал"],
  ];

  const body = document.body;
  const tab = body.dataset.tab || "result";
  const file = location.pathname.split("/").pop() || "index.html";
  const at = PAGES.findIndex(p => p[0] === file);

  // заголовок страницы
  const head = document.createElement("div");
  head.className = "page-head";
  const prev = at > 1 ? `<a href="${PAGES[at - 1][0]}">← ${PAGES[at - 1][1]}</a>` : "";
  const next = at >= 0 && at < PAGES.length - 1 ? `<a href="${PAGES[at + 1][0]}">${PAGES[at + 1][1]} →</a>` : "";
  head.innerHTML = `<h1>${body.dataset.title || document.title}</h1><span class="ver">${body.dataset.ver || ""}</span>
    <div class="nav"><a href="index.html">Оглавление</a>${prev}${next}
    <button class="toggle" type="button">Скрыть метки</button></div>`;
  head.querySelector("button").onclick = e => {
    body.classList.toggle("clean");
    e.target.textContent = body.classList.contains("clean") ? "Показать метки" : "Скрыть метки";
  };

  // окно
  const win = document.createElement("div");
  win.className = "window" + (body.dataset.width === "1280" ? " w1280" : "");
  const rail = (body.dataset.rail === "grouped" ? RAIL_GROUPED : RAIL).map(r => r[0] === "g"
    ? `<div class="grp">${r[1]}</div>`
    : `<div class="it ${r[0] === tab ? "on" : ""}" ${r[0] === "elements" || r[0] === "model" ? 'data-railkey="' + r[0] + '"' : ""}>
         <div class="ic">${r[1]}</div><div>${r[2]}</div>${r[3] ? '<span class="badge">' + (body.dataset.badge || "7") + "</span>" : ""}</div>`).join("");
  const env = body.dataset.env ? `<span class="chip" data-envchip>Окружение: ${body.dataset.env} ▾</span>` : "";
  win.innerHTML = `
    <div class="topbar">
      <div class="logo"></div><span class="lbl">Профиль</span>
      <div class="profile"><span>${body.dataset.profile || "Acme"}</span><span>▾</span></div>
      ${env}
      <span class="ib" title="Новый профиль — мастер">⊕</span><span class="ib">?</span>
      <span class="sp"></span>
      <span class="pill accent">▶ Сгенерировать${body.dataset.rail === "grouped" ? " ▾" : ""}</span>
      <span class="pill bar">✓ Проверить</span>
      ${body.dataset.rail === "grouped" ? "" : '<span class="pill bar" data-topscaffold>✦ Конфиг из проекта</span>'}
      <span class="ib">⟳</span><span class="ib" style="opacity:.4">■</span>
      <div class="win"><span>—</span><span>☐</span><span>✕</span></div>
    </div>
    <div class="body"><nav class="rail">${rail}</nav><div class="main"></div></div>`;
  const main = win.querySelector(".main");
  const tpl = document.getElementById("main");
  if (tpl) main.appendChild(tpl.content.cloneNode(true));

  const layout = document.createElement("div");
  layout.className = "layout";
  layout.appendChild(win);
  body.prepend(layout);
  body.prepend(head);

  // метки: data-mark на элементах окна (и data-mark-on у навигации: data-railkey)
  function place() {
    win.querySelectorAll(".mark").forEach(m => m.remove());
    const box = win.getBoundingClientRect();
    win.querySelectorAll("[data-mark]").forEach(el => {
      const r = el.getBoundingClientRect();
      const m = document.createElement("span");
      m.className = "num mark" + (el.dataset.markType === "idea" ? " idea" : "");
      m.textContent = el.dataset.mark;
      m.style.left = Math.max(2, r.left - box.left - 10) + "px";
      m.style.top = Math.max(2, r.top - box.top - 10) + "px";
      win.appendChild(m);
      if (el.dataset.markType !== "idea") el.classList.add("hot");
    });
  }
  const railMarks = (body.dataset.railMarks || "").split(",").filter(Boolean);
  railMarks.forEach(pair => {
    const [key, n] = pair.split(":");
    const el = win.querySelector(`[data-railkey="${key}"]`) || [...win.querySelectorAll(".rail .it")].find(i => i.textContent.includes(key));
    if (el) el.dataset.mark = n;
  });
  const topMarks = (body.dataset.topMarks || "").split(",").filter(Boolean);
  topMarks.forEach(pair => {
    const [key, n] = pair.split(":");
    const el = win.querySelector(`[data-${key}]`);
    if (el) el.dataset.mark = n;
  });
  window.addEventListener("load", place);
  window.addEventListener("resize", place);
  place();
})();
