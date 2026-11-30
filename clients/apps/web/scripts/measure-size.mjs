// Bundle size of the web app's first load (docs/m3-plan.md §1.3 item 7, §6 "Web").
//
//   pnpm --filter @yanki/web run build && pnpm --filter @yanki/web run size
//
// "First load" is what dist/index.html makes the browser fetch before the app can render: the
// entry script, every chunk Vite marks for modulepreload (the entry's static imports) and the
// stylesheets. Lazy chunks (routes behind `lazy`, editors, admin) are listed, not budgeted.
// Budget: 250 kB gzip (1 kB = 1024 bytes, as in @yanki/core's measure-size). Over the budget, or
// without a build, the script exits non-zero; CI can use it as the gate.

import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { brotliCompressSync, constants, gzipSync } from 'node:zlib';

const BUDGET = 250 * 1024;
const dist = resolve(dirname(fileURLToPath(import.meta.url)), '..', 'dist');
const indexPath = join(dist, 'index.html');

if (!existsSync(indexPath)) {
  console.error('dist/index.html not found: run `pnpm --filter @yanki/web run build` first.');
  process.exit(1);
}

const html = readFileSync(indexPath, 'utf8');

/** Local asset paths referenced by tags of the given shape in index.html. */
function referenced(pattern) {
  const paths = [];
  for (const match of html.matchAll(pattern)) {
    const url = match[1];
    if (url === undefined || /^[a-z]+:/i.test(url) || url.startsWith('//')) continue;
    paths.push(url.replace(/^\//, ''));
  }
  return paths;
}

const initial = new Set([
  ...referenced(/<script[^>]*\stype="module"[^>]*\ssrc="([^"]+)"/g),
  ...referenced(/<link[^>]*\srel="modulepreload"[^>]*\shref="([^"]+)"/g),
  ...referenced(/<link[^>]*\srel="stylesheet"[^>]*\shref="([^"]+)"/g),
]);

/** Every .js and .css file under dist, as dist-relative paths with forward slashes. */
function assets(dir) {
  const files = [];
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) files.push(...assets(path));
    else if (/\.(js|css)$/.test(entry.name)) files.push(relative(dist, path).replace(/\\/g, '/'));
  }
  return files;
}

function sizes(path) {
  const raw = readFileSync(join(dist, path));
  return {
    raw: raw.byteLength,
    gzip: gzipSync(raw, { level: 9 }).byteLength,
    brotli: brotliCompressSync(raw, { params: { [constants.BROTLI_PARAM_QUALITY]: 11 } })
      .byteLength,
  };
}

const kb = (bytes) => `${(bytes / 1024).toFixed(2)} kB`;
const row = (label, size) =>
  [
    label.padEnd(48),
    kb(size.raw).padStart(11),
    kb(size.gzip).padStart(11),
    kb(size.brotli).padStart(11),
  ].join('');
const sum = (rows) =>
  rows.reduce(
    (total, { size }) => ({
      raw: total.raw + size.raw,
      gzip: total.gzip + size.gzip,
      brotli: total.brotli + size.brotli,
    }),
    { raw: 0, gzip: 0, brotli: 0 },
  );

const all = assets(dist).map((path) => ({ path, size: sizes(path) }));
const missing = [...initial].filter((path) => !all.some((file) => file.path === path));
if (missing.length > 0) {
  console.error(`index.html references files that are not in dist: ${missing.join(', ')}`);
  process.exit(1);
}
const first = all.filter((file) => initial.has(file.path));
const lazy = all.filter((file) => !initial.has(file.path));

console.info('\n@yanki/web bundle size (vite build, gzip level 9, brotli quality 11)\n');
console.info(
  ['file'.padEnd(48), 'raw'.padStart(11), 'gzip'.padStart(11), 'brotli'.padStart(11)].join(''),
);
console.info('-'.repeat(81));
console.info('first load');
for (const { path, size } of first) console.info(row(`  ${path}`, size));
const firstTotal = sum(first);
console.info(row('  total', firstTotal));
console.info('lazy');
for (const { path, size } of lazy) console.info(row(`  ${path}`, size));
console.info(row('  total', sum(lazy)));
console.info('');

const verdict = firstTotal.gzip <= BUDGET ? 'within' : 'OVER';
console.info(
  `Budget ${kb(BUDGET)} gzip for the first load: ${verdict} (${kb(firstTotal.gzip)}).\n`,
);
if (firstTotal.gzip > BUDGET) process.exitCode = 1;
