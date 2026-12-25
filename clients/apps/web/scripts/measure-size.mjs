// Bundle size of the web app's first load (docs/m3-plan.md §1.3 item 7, §6 "Web").
//
//   pnpm size                  (from clients/: builds first, then measures)
//
// Run inside apps/web, it measures what dist holds: a dist older than the sources it was built
// from is refused (exit 1, with what to run), so a stale number cannot be reported.
//
// "First load" is what dist/index.html makes the browser fetch before the app can render: the
// entry script, every chunk Vite marks for modulepreload (the entry's static imports) and the
// stylesheets. Lazy chunks (routes behind `lazy`, editors, admin) are listed; the file interface's
// (M4, m4-web-files) have budgets of their own (`LAZY_BUDGETS`). Budget: 250 kB gzip (1 kB = 1024 bytes, as in @yanki/core's measure-size). Over the budget, or
// without a build, the script exits non-zero; CI can use it as the gate.

import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { brotliCompressSync, constants, gzipSync } from 'node:zlib';

const BUDGET = 250 * 1024;

/**
 * The file interface's lazy parts (docs/m4-plan.md T12), gzip, by the chunks named after their
 * modules (a part may be split between chunks; its budget is their sum): the uploads with the
 * core's upload entry, the thumbnail maker and the writing field's part (`runtime`, `Tray`;
 * measured 13.3 kB; 15 kB since the transfer waits on the server's 503 for as long as it lasts,
 * m4-files-followups, 14.59 kB then), a message's tiles (`AttachmentList`, 4.9 kB), the picture viewer (`Viewer`,
 * 2.0 kB), and the blurhash the first two share (1.0 kB).
 */
const LAZY_BUDGETS = [
  {
    label: 'files: uploads',
    chunks: /^assets\/(runtime|Tray)-[\w-]+\.js$/,
    count: 2,
    budget: 15 * 1024,
  },
  {
    label: 'files: tiles',
    chunks: /^assets\/AttachmentList-[\w-]+\.js$/,
    count: 1,
    budget: 5.5 * 1024,
  },
  {
    label: 'files: picture viewer',
    chunks: /^assets\/Viewer-[\w-]+\.js$/,
    count: 1,
    budget: 2.5 * 1024,
  },
  {
    label: 'files: blurhash',
    chunks: /^assets\/blurhash-[\w-]+\.js$/,
    count: 1,
    budget: 1.25 * 1024,
  },
  // The calls' idle chunk (docs/m5-plan.md T13, "Dalga 2'nin sırası"; m5-web-ring): the core's
  // calls entry, the ring and the call kit's stylesheet, loaded when the page is idle at feature
  // level 5; the conversation header's buttons, the band and "call back" join it
  // (m5-web-surfaces). Script and stylesheet together: 19.95 kB measured with the ring only
  // (17.42 + 2.53); 23.22 kB with the surfaces (20.69 + 2.53); 25 kB (the lead's); 25.36 kB with the
  // rules for a seat lost with the connection (m5-fix-calls-client), 25.5 kB since.
  {
    label: 'calls: idle chunk',
    chunks: /^assets\/calls(\.lazy)?-[\w-]+\.(js|css)$/,
    count: 2,
    budget: 25.5 * 1024,
  },
  // The service worker of web push (M5, T15 d): its own file at the root, never part of the first
  // load (measured 7.5 kB, most of it the message format's parser, which it carries for one line).
  {
    label: 'web push: service worker',
    chunks: /^sw\.js$/,
    count: 1,
    budget: 9 * 1024,
  },
  // The call's media (docs/m5-plan.md T13; docs/spike-media.md §4; m5-web-call): the media
  // library with the wrapper of ours (`room/media.ts`, `callMedia.ts`), loaded when a call opens.
  // Its measured size is not kept here (it ages with every change): `pnpm size` prints it, and
  // the size of a recorded commit is in the record (docs/m5-measurements.md). A version change of
  // the library measures this line again.
  {
    label: 'calls: media library',
    chunks: /^assets\/media-[\w-]+\.js$/,
    count: 1,
    budget: 150 * 1024,
  },
  // The call window (m5-web-call): the check before joining, the call, the strip; its script and
  // stylesheet, loaded with the media library. 17.60 kB measured (16.29 + 1.31).
  {
    label: 'calls: call window',
    chunks: /^assets\/CallRoom-[\w-]+\.(js|css)$/,
    count: 2,
    budget: 20 * 1024,
  },
  // The meeting's views (m5-web-meeting): the grid and the speaker view, screen sharing, the people
  // and the host's controls, with their catalog and stylesheet; loaded by the call window when the
  // call is a meeting or outgrew the small layout. 12.21 kB measured (11.44 + 0.76); 14 kB proposed.
  {
    label: 'calls: meeting views',
    chunks: /^assets\/Meeting-[\w-]+\.(js|css)$/,
    count: 2,
    budget: 14 * 1024,
  },
  // A meeting's link opened, or a meeting created (m5-web-meeting): loaded by the idle chunk once
  // calls are available; it opens the links left in the tab (m5-web-meeting-entry). 3.96 kB
  // measured; 4.06 kB with the links left later; 4.5 kB proposed.
  {
    label: 'calls: meeting link',
    chunks: /^assets\/link-[\w-]+\.js$/,
    count: 1,
    budget: 4.5 * 1024,
  },
  // The question asked before a button takes the person out of a running call, and the notice of a
  // meeting that started where nobody is rung (m5-fix-calls-surfaces): two lazy parts loaded by the
  // idle chunk when first needed. 1.18 and 1.50 kB measured; 1.5 and 2 kB (the lead's).
  {
    label: 'calls: leave question',
    chunks: /^assets\/LeaveQuestion-[\w-]+\.js$/,
    count: 1,
    budget: 1.5 * 1024,
  },
  {
    label: 'calls: meeting start notice',
    chunks: /^assets\/MeetingStarts-[\w-]+\.js$/,
    count: 1,
    budget: 2 * 1024,
  },
  // The note of a seat lost with the connection, with the way back (m5-fix-calls-client): loaded
  // by the idle chunk while a call runs. 1.78 kB measured.
  {
    label: 'calls: lost connection note',
    chunks: /^assets\/DroppedNote-[\w-]+\.js$/,
    count: 1,
    budget: 2 * 1024,
  },
];
const dist = resolve(dirname(fileURLToPath(import.meta.url)), '..', 'dist');
const indexPath = join(dist, 'index.html');

/** What to run for a number that is not stale: `pnpm size` from clients/ builds first. */
const RUN =
  'run `pnpm size` from clients/ (it builds first), or build with `pnpm --filter @yanki/web run build`';

if (!existsSync(indexPath)) {
  console.error(`dist/index.html not found: ${RUN}.`);
  process.exit(1);
}

/** A workspace package's folders that no build of the app reads. */
const PACKAGE_SKIP = new Set(['test', 'dist', 'coverage']);

/**
 * The newest file among what the build reads: the app's sources and settings, the workspace
 * packages' files (sources, manifests, the tokens' CSS), the lockfile. A checkout or an edit gives
 * a file the time it was written, so a build from before it is older than it.
 */
function newestInput() {
  const clients = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
  const web = join(clients, 'apps', 'web');
  let newest = { path: '', time: 0 };
  const consider = (path) => {
    const time = statSync(path).mtimeMs;
    if (time > newest.time) newest = { path, time };
  };
  const walk = (dir, skip = new Set()) => {
    if (!existsSync(dir)) return;
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      if (entry.name === 'node_modules') continue;
      const path = join(dir, entry.name);
      if (entry.isDirectory()) {
        // Tool caches (.turbo's logs are written after a build) and what only tests read.
        if (entry.name.startsWith('.') || skip.has(entry.name)) continue;
        walk(path, skip);
      } else consider(path);
    }
  };
  walk(join(web, 'src'));
  walk(join(web, 'public'));
  for (const file of ['index.html', 'vite.config.ts', 'package.json', 'tsconfig.json'])
    if (existsSync(join(web, file))) consider(join(web, file));
  const packages = join(clients, 'packages');
  for (const entry of readdirSync(packages, { withFileTypes: true })) {
    if (!entry.isDirectory()) continue;
    // The whole package (sources, manifests, and what sits beside them such as the tokens' CSS
    // that the first load imports), less what no build reads.
    walk(join(packages, entry.name), PACKAGE_SKIP);
  }
  if (existsSync(join(clients, 'pnpm-lock.yaml'))) consider(join(clients, 'pnpm-lock.yaml'));
  return { path: relative(clients, newest.path).replace(/\\/g, '/'), time: newest.time };
}

// A number measured from a build older than the sources is the old code's (it happened three
// times): refused, with what to run instead.
const built = statSync(indexPath).mtimeMs;
const input = newestInput();
if (input.time > built) {
  console.error(`dist is older than the sources (${input.path} changed after the build): ${RUN}.`);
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

for (const { label, chunks, count, budget } of LAZY_BUDGETS) {
  const found = lazy.filter((file) => chunks.test(file.path));
  if (found.length !== count) {
    console.error(`${label}: expected ${String(count)} chunk(s), found ${String(found.length)}.`);
    process.exitCode = 1;
    continue;
  }
  const gzip = sum(found).gzip;
  const within = gzip <= budget ? 'within' : 'OVER';
  console.info(`Budget ${kb(budget)} gzip for ${label}: ${within} (${kb(gzip)}).`);
  if (gzip > budget) process.exitCode = 1;
}

// The first load's scripts are the entry, the libraries and rolldown's runtime helper
// (vite.config.ts, `codeSplitting`; m5-web-diet). Any other first-load script means that rule
// broke (an edit to the groups, a rolldown upgrade) and the dozen small first-load chunks and
// their overhead are back.
const FIRST_LOAD_SCRIPT = /^assets\/(index|vendor|rolldown-runtime)-[\w-]+\.js$/;
const strays = first.filter(({ path }) => path.endsWith('.js') && !FIRST_LOAD_SCRIPT.test(path));
if (strays.length > 0) {
  console.error(
    `First load holds scripts other than index, vendor and rolldown-runtime: ${strays.map(({ path }) => path).join(', ')} (vite.config.ts, codeSplitting).`,
  );
  process.exitCode = 1;
}

const verdict = firstTotal.gzip <= BUDGET ? 'within' : 'OVER';
console.info(
  `Budget ${kb(BUDGET)} gzip for the first load: ${verdict} (${kb(firstTotal.gzip)}).\n`,
);
if (firstTotal.gzip > BUDGET) process.exitCode = 1;
