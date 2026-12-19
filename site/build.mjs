#!/usr/bin/env node
// Сборка статического сайта c4gen из гайдов docs/guide/*.md. Без зависимостей: нужен только Node.js 20+.
//
//   node site/build.mjs            → site/dist
//   node site/build.mjs --out dir  → другая папка
//
// В сборку попадают только страницы и файлы, перечисленные в site/site.json. Ссылка из Markdown на файл,
// которого нет в списке, становится обычным текстом и попадает в предупреждения: внутренние документы
// репозитория (бэклог, планы, исходники) на сайт не утекают даже по ссылке.

import { readFileSync, writeFileSync, mkdirSync, copyFileSync, rmSync, existsSync } from 'node:fs';
import { dirname, join, resolve, relative, posix } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const site = JSON.parse(readFileSync(join(root, 'site/site.json'), 'utf8'));
const outArg = process.argv.indexOf('--out');
const out = resolve(root, outArg > 0 ? process.argv[outArg + 1] : site.out);
const warnings = [];

// ---------------------------------------------------------------- карта ссылок: путь в репозитории → адрес на сайте
const targets = new Map();
for (const page of site.pages) targets.set(page.src, `${page.slug}.html`);
for (const [src, to] of Object.entries(site.aliases ?? {})) targets.set(src, to);
for (const asset of site.assets) targets.set(asset.src, asset.to);

// ---------------------------------------------------------------- Markdown → HTML (подмножество, которым написаны гайды)
const escape = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

/** Якорь заголовка как на GitHub: нижний регистр, без знаков препинания, пробелы → дефисы. */
export function slugify(text) {
  return text.toLowerCase().replace(/<[^>]+>/g, '').replace(/[^\p{L}\p{N}\s_-]/gu, '').trim().replace(/\s/g, '-');
}

function resolveLink(href, fromSrc) {
  if (/^(https?:|mailto:)/.test(href)) return { href, external: true };
  if (href.startsWith('#')) return { href };
  const [path, hash] = href.split('#');
  const repoPath = posix.normalize(posix.join(posix.dirname(fromSrc), path));
  const target = targets.get(repoPath);
  if (!target) return null;
  return { href: target + (hash ? `#${hash}` : '') };
}

function inline(text, fromSrc) {
  const codes = [];
  let s = text.replace(/`([^`]+)`/g, (_, code) => `\u0000${codes.push(escape(code)) - 1}\u0000`);
  s = escape(s);
  // картинки, затем ссылки
  s = s.replace(/!\[([^\]]*)\]\(([^)\s]+)\)/g, (_, alt, src) => {
    const link = resolveLink(src.replace(/&amp;/g, '&'), fromSrc);
    if (!link) { warnings.push(`${fromSrc}: картинка не в списке assets — ${src}`); return ''; }
    return `<img src="${link.href}" alt="${alt}" loading="lazy">`;
  });
  s = s.replace(/\[([^\]]+)\]\(([^)\s]+)\)/g, (_, label, href) => {
    const link = resolveLink(href.replace(/&amp;/g, '&'), fromSrc);
    if (!link) { warnings.push(`${fromSrc}: ссылка на файл вне сайта — ${href} (оставлен текст)`); return label; }
    return link.external ? `<a href="${link.href}" rel="noopener">${label}</a>` : `<a href="${link.href}">${label}</a>`;
  });
  s = s.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
  s = s.replace(/(^|[\s(«])\*([^*\s][^*]*)\*/g, '$1<em>$2</em>');
  return s.replace(/\u0000(\d+)\u0000/g, (_, i) => `<code>${codes[i]}</code>`);
}

function splitRow(line) {
  // ячейки по |, кроме | внутри `кода`
  const cells = [];
  let cell = '', inCode = false;
  for (const ch of line.trim().replace(/^\||\|$/g, '')) {
    if (ch === '`') inCode = !inCode;
    if (ch === '|' && !inCode) { cells.push(cell.trim()); cell = ''; } else cell += ch;
  }
  cells.push(cell.trim());
  return cells;
}

export function renderMarkdown(md, fromSrc) {
  const lines = md.replace(/\r\n/g, '\n').split('\n');
  const html = [];
  const headings = [];
  const used = new Map();
  let title = null;
  let i = 0;

  const isBlockStart = (l) => /^(#{1,6}\s|```|>|\s*[-*]\s|\s*\d+\.\s|\|)/.test(l);

  while (i < lines.length) {
    const line = lines[i];
    if (!line.trim()) { i++; continue; }

    const fence = line.match(/^```(\S*)/);
    if (fence) {
      const code = [];
      for (i++; i < lines.length && !lines[i].startsWith('```'); i++) code.push(lines[i]);
      i++;
      const lang = fence[1] ? ` class="language-${escape(fence[1])}"` : '';
      html.push(`<pre><code${lang}>${escape(code.join('\n'))}</code></pre>`);
      continue;
    }

    const heading = line.match(/^(#{1,6})\s+(.*)$/);
    if (heading) {
      const level = heading[1].length;
      const text = heading[2].trim();
      let id = slugify(text);
      const n = used.get(id) ?? 0;
      used.set(id, n + 1);
      if (n > 0) id += `-${n}`;
      if (level === 1 && title === null) { title = text.replace(/`/g, ''); }
      else headings.push({ level, id, text });
      html.push(`<h${level} id="${id}">${inline(text, fromSrc)}</h${level}>`);
      i++;
      continue;
    }

    if (line.startsWith('|') && i + 1 < lines.length && /^\|?\s*:?-{3,}/.test(lines[i + 1])) {
      const head = splitRow(line);
      i += 2;
      const rows = [];
      while (i < lines.length && lines[i].startsWith('|')) rows.push(splitRow(lines[i++]));
      const th = head.map((c) => `<th>${inline(c, fromSrc)}</th>`).join('');
      const body = rows.map((r) => `<tr>${r.map((c) => `<td>${inline(c, fromSrc)}</td>`).join('')}</tr>`).join('\n');
      html.push(`<div class="table"><table><thead><tr>${th}</tr></thead><tbody>\n${body}\n</tbody></table></div>`);
      continue;
    }

    if (line.startsWith('>')) {
      const quote = [];
      while (i < lines.length && lines[i].startsWith('>')) quote.push(lines[i++].replace(/^>\s?/, ''));
      html.push(`<blockquote>${renderMarkdown(quote.join('\n'), fromSrc).html}</blockquote>`);
      continue;
    }

    const list = line.match(/^(\s*)([-*]|\d+\.)\s+/);
    if (list) {
      const ordered = /\d/.test(list[2]);
      const items = [];
      while (i < lines.length) {
        const m = lines[i].match(/^(\s*)([-*]|\d+\.)\s+(.*)$/);
        if (m && /\d/.test(m[2]) === ordered) { items.push(m[3]); i++; continue; }
        if (lines[i].trim() && /^\s{2,}\S/.test(lines[i]) && items.length) { items[items.length - 1] += ' ' + lines[i].trim(); i++; continue; }
        break;
      }
      const tag = ordered ? 'ol' : 'ul';
      html.push(`<${tag}>${items.map((it) => `<li>${inline(it, fromSrc)}</li>`).join('\n')}</${tag}>`);
      continue;
    }

    const para = [];
    while (i < lines.length && lines[i].trim() && !(para.length && isBlockStart(lines[i]))) para.push(lines[i++].trim());
    const text = para.join(' ');
    // одиночная картинка — фигура
    if (/^!\[[^\]]*\]\([^)]+\)$/.test(text)) html.push(`<figure>${inline(text, fromSrc)}</figure>`);
    else html.push(`<p>${inline(text, fromSrc)}</p>`);
  }
  return { title, headings, html: html.join('\n') };
}

// ---------------------------------------------------------------- страницы
function nav(current) {
  return site.pages.map((p) =>
    `<li><a href="${p.slug}.html"${p.slug === current ? ' aria-current="page"' : ''}>${escape(p.nav)}</a></li>`).join('\n');
}

function layout({ title, body, current, toc = '', pager = '' }) {
  const full = current === 'index' ? `${site.title} — ${site.description}` : `${title} · ${site.title}`;
  return `<!DOCTYPE html>
<html lang="ru">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${escape(full)}</title>
<meta name="description" content="${escape(site.description)}">
<link rel="icon" href="data:image/svg+xml,%3Csvg xmlns=%22http://www.w3.org/2000/svg%22 viewBox=%220 0 32 32%22%3E%3Crect width=%2232%22 height=%2232%22 rx=%227%22 fill=%22%2326A69A%22/%3E%3Ctext x=%2216%22 y=%2221%22 font-size=%2213%22 font-family=%22sans-serif%22 font-weight=%22800%22 text-anchor=%22middle%22 fill=%22%23381E72%22%3EC4%3C/text%3E%3C/svg%3E">
<link rel="stylesheet" href="assets/style.css">
</head>
<body class="${current === 'index' ? 'home' : 'doc'}">
<header class="top">
  <a class="brand" href="index.html"><span class="logo" aria-hidden="true">C4</span>${escape(site.title)}</a>
  <nav class="top-nav" aria-label="Разделы">
    <a href="walkthrough.html">Пример на Acme</a>
    <a href="reading.html">Как читать схему</a>
    <a href="config.html">Конфигурация</a>
    <a class="button" href="quick-start.html">Быстрый старт</a>
  </nav>
</header>
${current === 'index' ? body : `<div class="layout">
<nav class="side" aria-label="Гайды"><p class="side-title">Гайды</p><ul>
${nav(current)}
</ul></nav>
<main class="content">
<article>
${body}
</article>
${pager}
</main>
${toc}
</div>`}
<footer class="bottom">
  <p>c4gen — генератор модели C4 для LikeC4. Примеры на сайте построены на демо-стенде Acme и синтетических данных.</p>
</footer>
</body>
</html>
`;
}

rmSync(out, { recursive: true, force: true });
mkdirSync(join(out, 'assets'), { recursive: true });

site.pages.forEach((page, index) => {
  const md = readFileSync(join(root, page.src), 'utf8');
  const doc = renderMarkdown(md, page.src);
  const h2 = doc.headings.filter((h) => h.level === 2);
  const toc = h2.length > 2
    ? `<nav class="toc" aria-label="На странице"><p class="side-title">На странице</p><ul>${h2.map((h) => `<li><a href="#${h.id}">${inline(h.text, page.src)}</a></li>`).join('')}</ul></nav>`
    : '';
  const prev = site.pages[index - 1], next = site.pages[index + 1];
  const pager = `<nav class="pager" aria-label="Соседние страницы">${prev ? `<a class="prev" href="${prev.slug}.html">← ${escape(prev.nav)}</a>` : '<span></span>'}${next ? `<a class="next" href="${next.slug}.html">${escape(next.nav)} →</a>` : ''}</nav>`;
  writeFileSync(join(out, `${page.slug}.html`), layout({ title: doc.title ?? page.nav, body: doc.html, current: page.slug, toc, pager }));
});

const home = readFileSync(join(root, site.home), 'utf8')
  .replace('<!-- guides -->', site.pages.map((p) => {
    const md = readFileSync(join(root, p.src), 'utf8');
    const lead = md.split('\n').find((l) => l.trim() && !/^(#|\||```|>|!\[)/.test(l)) ?? '';
    const text = inline(lead.replace(/\[([^\]]+)\]\([^)]+\)/g, '$1'), p.src).replace(/<[^>]+>/g, '');
    const short = text.length > 150 ? text.slice(0, text.lastIndexOf(' ', 150)) + '…' : text;
    return `<a class="card" href="${p.slug}.html"><h3>${escape(p.nav)}</h3><p>${short}</p></a>`;
  }).join('\n'));
writeFileSync(join(out, 'index.html'), layout({ title: site.title, body: home, current: 'index' }));
writeFileSync(join(out, '404.html'), layout({ title: 'Страница не найдена', current: '404',
  body: '<h1>Страница не найдена</h1><p>Начните с <a href="index.html">главной</a> или с <a href="quick-start.html">быстрого старта</a>.</p>' })
  .replace('<head>\n', `<head>\n<base href="${site.basePath}">\n`));
writeFileSync(join(out, '.nojekyll'), '');

for (const asset of site.assets) {
  const from = join(root, asset.src);
  if (!existsSync(from)) { warnings.push(`нет файла из assets: ${asset.src}`); continue; }
  mkdirSync(dirname(join(out, asset.to)), { recursive: true });
  copyFileSync(from, join(out, asset.to));
}

console.log(`Сайт: ${relative(root, out) || out} — страниц ${site.pages.length + 1}, файлов ${site.assets.length}`);
for (const w of [...new Set(warnings)]) console.log(`  ! ${w}`);
