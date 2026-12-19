#!/usr/bin/env node
// Проверка собранного сайта так, как его увидит GitHub Pages в подпапке /c4gen-site/:
// поднимает локальный сервер, обходит все страницы и проверяет ссылки, якоря, картинки и состав файлов.
//
//   node site/check.mjs                 → проверить site/dist
//   node site/check.mjs --serve         → только открыть сайт: http://localhost:4173/c4gen-site/
//   node site/check.mjs --port 4173
//
// Без зависимостей. Код выхода 1 — найдены ошибки.

import { createServer } from 'node:http';
import { readFileSync, existsSync, statSync, readdirSync } from 'node:fs';
import { dirname, join, resolve, extname, relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const site = JSON.parse(readFileSync(join(root, 'site/site.json'), 'utf8'));
const dist = resolve(root, site.out);
const base = site.basePath;
const arg = (name) => process.argv.indexOf(name);
const port = arg('--port') > 0 ? Number(process.argv[arg('--port') + 1]) : 4173;

const types = { '.html': 'text/html; charset=utf-8', '.css': 'text/css', '.png': 'image/png', '.svg': 'image/svg+xml', '.js': 'text/javascript' };

const server = createServer((req, res) => {
  const url = decodeURIComponent(new URL(req.url, 'http://x').pathname);
  if (!url.startsWith(base)) { res.writeHead(404); return res.end('outside base'); }
  let file = join(dist, url.slice(base.length));
  if (existsSync(file) && statSync(file).isDirectory()) file = join(file, 'index.html');
  if (!existsSync(file)) {
    res.writeHead(404, { 'content-type': types['.html'] });
    return res.end(existsSync(join(dist, '404.html')) ? readFileSync(join(dist, '404.html')) : 'not found');
  }
  res.writeHead(200, { 'content-type': types[extname(file)] ?? 'application/octet-stream' });
  res.end(readFileSync(file));
});

if (!existsSync(dist)) { console.error(`Нет ${relative(root, dist)}: сначала node site/build.mjs`); process.exit(1); }
await new Promise((ok) => server.listen(port, '127.0.0.1', ok));
const origin = `http://127.0.0.1:${port}`;

if (process.argv.includes('--serve')) {
  console.log(`Сайт: http://localhost:${port}${base}  (Ctrl+C — остановить)`);
} else {
  const errors = [];
  const pages = new Map();          // url → html
  const queue = [`${origin}${base}`];
  const seen = new Set();
  const anchors = [];

  while (queue.length) {
    const url = queue.shift();
    if (seen.has(url)) continue;
    seen.add(url);
    const res = await fetch(url);
    if (res.status !== 200) { errors.push(`${res.status} ${url.replace(origin, '')}`); continue; }
    if (!(res.headers.get('content-type') ?? '').startsWith('text/html')) continue;
    const html = await res.text();
    pages.set(url, html);
    for (const [, attr, value] of html.matchAll(/\s(href|src)="([^"]*)"/g)) {
      if (value.startsWith("data:") || (/^(https?:|mailto:)/.test(value) && !value.startsWith(origin))) continue;
      if (value.startsWith('/') && !value.startsWith(base)) { errors.push(`${url.replace(origin, '')}: абсолютная ссылка мимо ${base}: ${value}`); continue; }
      const target = new URL(value, url);
      if (target.hash) anchors.push({ from: url, target: target.href });
      target.hash = '';
      if (attr === 'href' || attr === 'src') queue.push(target.href);
    }
  }

  for (const { from, target } of anchors) {
    const [page, hash] = target.split('#');
    const html = pages.get(page);
    const id = decodeURIComponent(hash);
    if (html && !html.includes(`id="${id}"`)) errors.push(`${from.replace(origin, '')}: нет якоря #${id} на ${page.replace(origin, '')}`);
  }

  // состав: только страницы и файлы из site.json
  const expected = new Set(['index.html', '404.html', '.nojekyll', ...site.pages.map((p) => `${p.slug}.html`), ...site.assets.map((a) => a.to)]);
  const walk = (dir) => readdirSync(dir, { withFileTypes: true }).flatMap((e) => e.isDirectory() ? walk(join(dir, e.name)) : [join(dir, e.name)]);
  const files = walk(dist).map((f) => relative(dist, f).split(sep).join('/'));
  for (const f of files) if (!expected.has(f)) errors.push(`лишний файл в сборке: ${f}`);
  for (const f of expected) if (!files.includes(f)) errors.push(`нет файла: ${f}`);
  const reached = new Set([...seen].map((u) => u.replace(`${origin}${base}`, '') || 'index.html'));
  for (const f of expected) if (!['404.html', '.nojekyll'].includes(f) && !reached.has(f)) errors.push(`на файл нет ссылок: ${f}`);

  // утечки: внутренние документы и данные, которым не место на публичном сайте
  const forbidden = [/docs\/(backlog|plans|design|adr)\b/, /backlog\.md/, /CLAUDE\.md|AGENTS\.md|PROMPT\.md/, /check\.log/, /mapping\.json"/,
    /[A-Za-z]:\\Users\\/, /\/home\/[a-z]/, /[\w.+-]+@[\w-]+\.[\w.]+/];
  for (const f of files.filter((f) => f.endsWith('.html'))) {
    const text = readFileSync(join(dist, f), 'utf8');
    for (const re of forbidden) { const m = text.match(re); if (m) errors.push(`${f}: похоже на внутреннее — «${m[0]}»`); }
  }

  // 404 в подпапке
  const missing = await fetch(`${origin}${base}nope/deeper.html`);
  const html404 = await missing.text();
  if (missing.status !== 404 || !html404.includes(`<base href="${base}">`)) errors.push('404.html не отдаётся или без <base>');

  console.log(`Проверено: страниц ${pages.size}, адресов ${seen.size}, якорей ${anchors.length}, файлов ${files.length} (база ${base})`);
  if (errors.length) { for (const e of errors) console.log(`  ✗ ${e}`); }
  else console.log('Ошибок нет.');
  server.close();
  process.exitCode = errors.length ? 1 : 0;
}
