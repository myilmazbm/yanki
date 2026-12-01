// Web measurement of docs/m3-plan.md section 6 ("Web"): cold start to the first paint of the
// timeline from the local store and to ready-to-write, a conversation switch, and Spike C's frame
// measurement in a conversation of 100,000 messages, at native speed and under 4x CPU throttling,
// as the median of at least five runs. Never run in CI (no GPU, noisy runners: decision K1 (b)).
//
//   node clients/tools/web-perf/measure.mjs [--runs 5] [--modes native,4x] [--variants fix,spike-c]
//
// It builds the web app (the product build, and once more with Spike C's list settings to measure
// the jump while scrolling up before the fix), serves each build on localhost with a stand-in for
// the one HTTP call a signed-in start needs (the session), seeds the app's IndexedDB store in a
// browser profile once (500 conversations x 200 messages plus one of 100,000; a third of them
// thread replies), and drives the installed Microsoft Edge through playwright-core (channel
// "msedge"; nothing is downloaded). No realtime node runs: the app starts from its local store
// with the connection down, which is what a cold start paints first anyway. See README.md.
import {
  createReadStream,
  existsSync,
  mkdirSync,
  readFileSync,
  statSync,
  writeFileSync,
} from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, extname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import * as esbuild from 'esbuild';
import { chromium } from 'playwright-core';
// The one production build of the web app, shared with the end-to-end rig (apps/web/e2e/rig).
import { buildWeb } from '../../apps/web/e2e/rig/web-build.ts';

const here = dirname(fileURLToPath(import.meta.url));

const { values: args } = parseArgs({
  options: {
    runs: { type: 'string', default: '5' },
    modes: { type: 'string', default: 'native,4x' },
    variants: { type: 'string', default: 'fix,spike-c' },
    work: { type: 'string', default: join(tmpdir(), 'yanki-web-perf') },
    'skip-build': { type: 'boolean', default: false },
    // Sample the main thread while scrolling up (an unminified build, so names are readable).
    profile: { type: 'boolean', default: false },
    port: { type: 'string', default: '5199' },
    // The effective feature level the app runs at: 0 (no node, as before) or 3, where an in-page
    // stand-in for the WebSocket answers Hello with a Welcome of that level, then ReplayComplete,
    // and stays silent (the M3 rows: pressable reactions, thread summaries, the M3 actions).
    'feature-level': { type: 'string', default: '0' },
  },
});
const RUNS = Number(args.runs);
const MODES = args.modes.split(',').map((mode) => (mode === '4x' ? 4 : 1));
const VARIANTS = args.variants.split(',');
const WORK = resolve(args.work);
const PORT = Number(args.port);
const BASE = `http://localhost:${String(PORT)}`;
/** Full-HD office monitor at 100 % (Spike C's viewport). */
const VIEWPORT = { width: 1920, height: 1080 };
const SCROLL_SPEED = 5000;
const FRAME_60 = 1000 / 60;
const ON_BUDGET_MS = 20;

const USER_ID = '0193a2b4-0000-7000-8000-00000000aaaa';
const SESSION = {
  sessionId: '0193a2b4-0000-7000-8000-00000000bbbb',
  userId: USER_ID,
  homeDomain: 'corp.example',
  displayName: 'Perf User',
  isOrgAdmin: false,
};
const SEED = {
  conversations: 500,
  messagesEach: 200,
  bigMessages: 100_000,
  // A conversation whose reader stopped 4,000 messages ago: it opens at its first unread one.
  unreadMessages: 5_000,
  unreadFrom: 1_001,
};

// ---- Builds -------------------------------------------------------------------------------

async function buildVariant(variant) {
  const outDir = join(WORK, 'build', variant.replace(/[^a-z0-9-]/gi, '_'));
  if (args['skip-build'] && existsSync(join(outDir, 'index.html'))) return outDir;
  console.log(`building ${variant} …`);
  await buildWeb({
    outDir,
    ...(variant === 'fix' ? {} : { env: { VITE_YANKI_TIMELINE_VARIANT: variant } }),
    ...(args.profile ? { minify: false } : {}),
  });
  return outDir;
}

async function seedBundle() {
  const result = await esbuild.build({
    entryPoints: [join(here, 'seed.ts')],
    bundle: true,
    write: false,
    format: 'iife',
    platform: 'browser',
    target: 'es2022',
    logLevel: 'warning',
  });
  return result.outputFiles[0].text;
}

// ---- The stand-in server ----------------------------------------------------------------------

const TYPES = {
  '.html': 'text/html',
  '.js': 'text/javascript',
  '.css': 'text/css',
  '.svg': 'image/svg+xml',
};

function serve() {
  let root = '';
  const server = createServer((request, response) => {
    const path = new URL(request.url ?? '/', BASE).pathname;
    response.setHeader('Cache-Control', 'no-cache');
    if (path === '/api/v1/auth/session') {
      response.setHeader('Content-Type', 'application/json');
      response.end(JSON.stringify(SESSION));
      return;
    }
    if (path.startsWith('/api/')) {
      response.statusCode = 503;
      response.end();
      return;
    }
    if (path === '/__perf/blank') {
      response.setHeader('Content-Type', 'text/html');
      response.end('<!doctype html><title>seed</title><body></body>');
      return;
    }
    let file = join(root, path);
    if (!file.startsWith(root) || !existsSync(file) || statSync(file).isDirectory())
      file = join(root, 'index.html');
    response.setHeader('Content-Type', TYPES[extname(file)] ?? 'application/octet-stream');
    createReadStream(file).pipe(response);
  });
  // No realtime node: the WebSocket upgrade is refused, the app stays "connecting".
  server.on('upgrade', (_request, socket) => socket.destroy());
  return new Promise((resolveServer) => {
    server.listen(PORT, 'localhost', () =>
      resolveServer({
        use: (dir) => {
          root = dir;
        },
        close: () => new Promise((done) => server.close(done)),
      }),
    );
  });
}

// ---- Browser ----------------------------------------------------------------------------------

const probe = readFileSync(join(here, 'probe.js'), 'utf8');
const FEATURE_LEVEL = Number(args['feature-level']);

/**
 * The WebSocket stand-in for `--feature-level`: the frames are the protocol's proto3 JSON. The
 * Welcome's heartbeat interval is an hour, so the client never finds the link dead while measuring.
 */
function welcomeScript(level) {
  const welcome = JSON.stringify({
    welcome: {
      sessionId: SESSION.sessionId,
      userId: USER_ID,
      nodeId: 'perf',
      heartbeatIntervalMs: 3_600_000,
      featureLevel: level,
    },
  });
  const replayComplete = JSON.stringify({ replayComplete: {} });
  return `(() => {
  class StandInSocket {
    constructor(url) {
      this.url = url; this.readyState = 0; this.protocol = ''; this.extensions = '';
      this.binaryType = 'blob'; this.bufferedAmount = 0;
      this.onopen = null; this.onmessage = null; this.onclose = null; this.onerror = null;
      setTimeout(() => { this.readyState = 1; this.onopen?.({ type: 'open' }); }, 0);
    }
    send(text) {
      if (this.welcomed || !String(text).includes('"hello"')) return;
      this.welcomed = true;
      setTimeout(() => {
        this.onmessage?.({ data: ${JSON.stringify(welcome)} });
        this.onmessage?.({ data: ${JSON.stringify(replayComplete)} });
      }, 0);
    }
    close(code = 1000, reason = '') {
      if (this.readyState === 3) return;
      this.readyState = 3;
      setTimeout(() => { this.onclose?.({ code, reason, wasClean: true }); }, 0);
    }
  }
  Object.assign(StandInSocket, { CONNECTING: 0, OPEN: 1, CLOSING: 2, CLOSED: 3 });
  window.WebSocket = StandInSocket;
})();`;
}

async function launch(profile) {
  const context = await chromium.launchPersistentContext(profile, {
    channel: 'msedge',
    headless: true,
    viewport: VIEWPORT,
    deviceScaleFactor: 1,
    // Spike C: GPU compositing, no display vsync and no frame-rate limit, so a frame interval
    // above 16.7 ms on the virtual 60 Hz clock means the frame's own work did not fit.
    args: ['--disable-gpu-vsync', '--disable-frame-rate-limit'],
  });
  await context.addInitScript({ content: probe });
  if (FEATURE_LEVEL > 0) await context.addInitScript({ content: welcomeScript(FEATURE_LEVEL) });
  const page = context.pages()[0] ?? (await context.newPage());
  page.on('pageerror', (error) => console.error(`  page error: ${error.message}`));
  return { context, page };
}

async function ensureSeed(profile, bundle) {
  const marker = join(profile, 'yanki-seed.json');
  if (existsSync(marker)) return JSON.parse(readFileSync(marker, 'utf8'));
  mkdirSync(profile, { recursive: true });
  console.log('seeding the local store (once per profile) …');
  const { context, page } = await launch(profile);
  try {
    await page.goto(`${BASE}/__perf/blank`);
    await page.addScriptTag({ content: bundle });
    const result = await page.evaluate((spec) => window.__yankiSeed(spec), {
      databaseName: `yanki-chat-${USER_ID}`,
      userId: USER_ID,
      ...SEED,
    });
    writeFileSync(marker, JSON.stringify(result));
    console.log(`  ${String(result.messages)} messages in ${(result.ms / 1000).toFixed(1)} s`);
    return result;
  } finally {
    await context.close();
  }
}

function frameStats(recording) {
  const intervals = [];
  for (let index = 1; index < recording.stamps.length; index += 1)
    intervals.push(recording.stamps[index] - recording.stamps[index - 1]);
  const sorted = [...intervals].sort((a, b) => a - b);
  const duration = intervals.reduce((a, b) => a + b, 0);
  let dropped = 0;
  for (const interval of intervals) dropped += Math.max(0, Math.round(interval / FRAME_60) - 1);
  const slots = duration / FRAME_60;
  return {
    frames: intervals.length,
    p99: sorted[Math.max(0, Math.ceil(0.99 * sorted.length) - 1)] ?? 0,
    longest: sorted.at(-1) ?? 0,
    overBudgetPct:
      intervals.length === 0
        ? 0
        : (100 * intervals.filter((d) => d > ON_BUDGET_MS).length) / intervals.length,
    delivered60Pct: slots === 0 ? 100 : 100 * (1 - Math.min(dropped, slots) / slots),
    maxJumpPx: recording.maxJumpPx,
    jumpFrames: recording.jumpFrames,
    maxRows: recording.maxRows,
    rowsPrepended: recording.rowsPrepended,
    scrolledPx: recording.scrolledPx,
    longFrames: recording.longFrames.length,
  };
}

async function runOnce(profile, seed, variant, throttle, run) {
  const { context, page } = await launch(profile);
  try {
    const cdp = await context.newCDPSession(page);
    const { product } = await cdp.send('Browser.getVersion');
    await cdp.send('Emulation.setCPUThrottlingRate', { rate: throttle });
    const [first, ...others] = seed.conversationIds;
    // Cold start: a new browser process opening a conversation from the local store.
    await page.goto(`${BASE}/chat/${first}`);
    const cold = await page.evaluate(() => window.__perf.coldStart);
    const listOnly = {
      browser: product,
      variant,
      throttle,
      run,
      coldListMs: cold.listRow,
      coldAppListMs: cold.listRow === null ? null : cold.listRow - cold.documentAt,
      coldDocumentMs: cold.documentAt,
    };
    // A build without the timeline on the conversation's route (before m3-web-stitch): the list only.
    if (cold.firstRow === null) return listOnly;
    // What the rows were drawn at: pressable reaction chips exist only at feature level 3.
    listOnly.pressableChips = await page.evaluate(
      () => document.querySelectorAll('[data-row] button[aria-pressed]').length,
    );
    // Conversation switch: the route changes, until the newest row of the other one is painted.
    const switches = [];
    for (let index = 0; index < 5; index += 1) {
      const target = others[(run * 5 + index) % others.length];
      switches.push(
        await page.evaluate(
          ([id, seq]) => window.__perf.open(`/chat/${id}`, seq),
          [target, SEED.messagesEach],
        ),
      );
    }
    // The same five again (m3-measure, §1.3 item 7): their messages were read from the local store
    // above, so this is the switch from memory; the five above are the first opens from the store.
    const switchesBack = [];
    for (let index = 0; index < 5; index += 1) {
      const target = others[(run * 5 + index) % others.length];
      switchesBack.push(
        await page.evaluate(
          ([id, seq]) => window.__perf.open(`/chat/${id}`, seq),
          [target, SEED.messagesEach],
        ),
      );
    }
    // Opening a conversation whose first unread message is 4,000 messages back.
    const unreadOpen = await page.evaluate(
      async ([id, seq]) => {
        // A build that cannot open there (it pages back at most 2,000 rows) never paints the row:
        // its time is null, and the time until its timeline shows rows of this conversation is kept.
        // Only rows of the list this navigation drew count (probe.js, `freshRow`): the previous
        // conversation's rows are still in the DOM when the path changes.
        const before = window.__perf.feeds();
        const started = window.__perf.navigate(`/chat/${id}`);
        const shown = (test) => window.__perf.when(test, 15_000).catch(() => null);
        const settled = await shown(
          () =>
            document.querySelector('[aria-busy="true"]') === null &&
            window.__perf.freshRow('[data-row][data-seq]', before),
        );
        const painted = await shown(() => window.__perf.freshRow(`[data-seq="${seq}"]`, before));
        return {
          ms: painted === null ? null : painted - started,
          settledMs: settled === null ? null : settled - started,
          rows: window.__perf.timelineRows(),
        };
      },
      [seed.unreadId, SEED.unreadFrom],
    );
    // The 100k conversation: open, write at a window of one page, scroll up through history
    // (pages prepend from the device), write again at the grown window, jump to a seq.
    const bigOpen = await page.evaluate(
      ([id, seq]) => window.__perf.open(`/chat/${id}`, seq),
      [seed.bigId, SEED.bigMessages],
    );
    await page.waitForTimeout(500);
    const sendSmall = await page.evaluate(
      async (text) => {
        const [frames, sent] = await Promise.all([
          window.__perf.record(1500),
          window.__perf.send(text),
        ]);
        return { frames, sent };
      },
      `perf small ${String(run)}`,
    );
    await page.waitForTimeout(500);
    if (args.profile) {
      await cdp.send('Profiler.enable');
      await cdp.send('Profiler.setSamplingInterval', { interval: 200 });
      await cdp.send('Profiler.start');
    }
    const scroll = await page.evaluate((speed) => window.__perf.record(6000, -speed), SCROLL_SPEED);
    if (args.profile) {
      const { profile } = await cdp.send('Profiler.stop');
      console.log(
        `\n  main thread while scrolling up, most self time:\n${topSelfTime(profile, 25).join('\n')}`,
      );
    }
    await page.waitForTimeout(500);
    const sendLarge = await page.evaluate(
      async (text) => {
        const [frames, sent] = await Promise.all([
          window.__perf.record(1500),
          window.__perf.send(text),
        ]);
        return { frames, sent };
      },
      `perf large ${String(run)}`,
    );
    const jumpSeq = SEED.bigMessages - 150;
    const jump = await page.evaluate(
      ([id, seq]) => window.__perf.open(`/chat/${id}?seq=${String(seq)}`, seq),
      [seed.bigId, jumpSeq],
    );
    // The two sends stay queued (no node): drop them so the next run starts alike.
    await page.goto(`${BASE}/__perf/blank`);
    await page.addScriptTag({ content: await seedBundleCached() });
    await page.evaluate((name) => window.__yankiClearOutbox(name), `yanki-chat-${USER_ID}`);
    return {
      ...listOnly,
      unreadOpenMs: unreadOpen.ms,
      unreadSettledMs: unreadOpen.settledMs,
      unreadOpenRows: unreadOpen.rows,
      coldFirstRowMs: cold.firstRow,
      coldReadyMs: cold.ready,
      coldAppFirstRowMs: cold.firstRow - cold.documentAt,
      switchMs: median(switches),
      switchBackMs: median(switchesBack),
      bigOpenMs: bigOpen,
      sendSmallMs: sendSmall.sent.ms,
      sendSmallLongest: frameStats(sendSmall.frames).longest,
      sendLargeMs: sendLarge.sent.ms,
      sendLargeLongest: frameStats(sendLarge.frames).longest,
      scroll: frameStats(scroll),
      jumps: scroll.jumps.slice(0, 10),
      jumpMs: jump,
    };
  } finally {
    await context.close();
  }
}

/** Top self-time entries of a V8 CPU profile (Spike C's helper). */
function topSelfTime(profile, count) {
  const byNode = new Map(profile.nodes.map((node) => [node.id, node]));
  const self = new Map();
  const samples = profile.samples ?? [];
  const deltas = profile.timeDeltas ?? [];
  for (let index = 0; index < samples.length; index += 1) {
    const node = byNode.get(samples[index]);
    if (node === undefined) continue;
    const { functionName, url, lineNumber } = node.callFrame;
    const key = `${functionName || '(anonymous)'}  ${url.split('/').pop() ?? ''}:${String(lineNumber + 1)}`;
    self.set(key, (self.get(key) ?? 0) + (deltas[index] ?? 0) / 1000);
  }
  return [...self.entries()]
    .sort((a, b) => b[1] - a[1])
    .slice(0, count)
    .map(([key, ms]) => `${ms.toFixed(1).padStart(8)} ms  ${key}`);
}

let cachedBundle;
async function seedBundleCached() {
  cachedBundle ??= await seedBundle();
  return cachedBundle;
}

function median(values) {
  const sorted = values.filter((value) => typeof value === 'number').sort((a, b) => a - b);
  if (sorted.length === 0) return NaN;
  const middle = Math.floor(sorted.length / 2);
  return sorted.length % 2 === 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
}

function summary(results) {
  const rows = [];
  const metric = (name, pick, digits = 1) => {
    const values = results
      .map((result) => {
        try {
          return pick(result);
        } catch {
          return undefined;
        }
      })
      .filter((value) => typeof value === 'number' && !Number.isNaN(value));
    if (values.length === 0) return;
    const sorted = [...values].sort((a, b) => a - b);
    rows.push(
      `| ${name} | ${median(values).toFixed(digits)} | ${sorted[0].toFixed(digits)}–${sorted.at(-1).toFixed(digits)} |`,
    );
  };
  metric('cold start → first conversation list row painted, ms', (r) => r.coldListMs);
  metric('cold start: HTML arrived → first list row painted, ms (the app)', (r) => r.coldAppListMs);
  metric('cold start → first timeline row painted, ms', (r) => r.coldFirstRowMs);
  metric('cold start → ready to write, ms', (r) => r.coldReadyMs);
  metric(
    'cold start: the page HTML arrived, ms (a browser-side wait in some runs)',
    (r) => r.coldDocumentMs,
  );
  metric(
    'cold start: HTML arrived → first timeline row painted, ms (the app)',
    (r) => r.coldAppFirstRowMs,
  );
  metric('conversation switch → newest row painted, ms (median of 5 per run)', (r) => r.switchMs);
  metric(
    'switch back to one of those five (in memory) → newest row painted, ms (median of 5 per run)',
    (r) => r.switchBackMs,
  );
  metric('100k conversation open → newest row painted, ms', (r) => r.bigOpenMs);
  metric(
    'scroll up 6 s at 5000 px/s: 60 Hz frames delivered, %',
    (r) => r.scroll.delivered60Pct,
    2,
  );
  metric('scroll up: frames over 20 ms, %', (r) => r.scroll.overBudgetPct, 2);
  metric('scroll up: p99 frame, ms', (r) => r.scroll.p99);
  metric('scroll up: longest frame, ms', (r) => r.scroll.longest);
  metric('scroll up: largest jump of a followed row, px', (r) => r.scroll.maxJumpPx);
  metric('scroll up: frames with a jump > 1 px', (r) => r.scroll.jumpFrames, 0);
  metric('scroll up: rows prepended', (r) => r.scroll.rowsPrepended, 0);
  metric('scroll up: most rows in the DOM', (r) => r.scroll.maxRows, 0);
  metric('send at a 50-row window → pending row painted, ms', (r) => r.sendSmallMs);
  metric('send at a 50-row window: longest frame, ms', (r) => r.sendSmallLongest);
  metric('send at the grown window → pending row painted, ms', (r) => r.sendLargeMs);
  metric('send at the grown window: longest frame, ms', (r) => r.sendLargeLongest);
  metric('jump to a seq → target row painted, ms', (r) => r.jumpMs);
  metric('open at a first unread 4,000 back → its row painted, ms', (r) => r.unreadOpenMs);
  metric(
    'open at a first unread 4,000 back → rows shown, no spinner, ms',
    (r) => r.unreadSettledMs,
  );
  metric('open at a first unread 4,000 back: timeline rows in the DOM', (r) => r.unreadOpenRows, 0);
  console.log(
    `first unread row reached in ${String(results.filter((r) => typeof r.unreadOpenMs === 'number').length)} of ${String(results.filter((r) => 'unreadOpenRows' in r).length)} runs`,
  );
  return ['| measure | median | min–max |', '|---|---|---|', ...rows].join('\n');
}

// ---- Main -------------------------------------------------------------------------------------

mkdirSync(WORK, { recursive: true });
const builds = {};
for (const variant of VARIANTS) builds[variant] = await buildVariant(variant);
const bundle = await seedBundleCached();
const server = await serve();
const profile = join(WORK, 'profile');
try {
  server.use(builds[VARIANTS[0]]);
  const seed = await ensureSeed(profile, bundle);
  const all = [];
  for (const variant of VARIANTS) {
    server.use(builds[variant]);
    for (const throttle of MODES) {
      const results = [];
      for (let run = 0; run < RUNS; run += 1) {
        process.stdout.write(
          `${variant} ${throttle === 1 ? 'native' : `${String(throttle)}x`} run ${String(run + 1)}/${String(RUNS)} … `,
        );
        const result = await runOnce(profile, seed, variant, throttle, run);
        console.log(
          result.coldFirstRowMs === undefined
            ? `list ${String(Math.round(result.coldListMs))} ms (no timeline on the route)`
            : `list ${String(Math.round(result.coldListMs))} ms, first row ${result.coldFirstRowMs.toFixed(0)} ms (app ${result.coldAppFirstRowMs.toFixed(0)}), jump ${result.scroll.maxJumpPx.toFixed(0)} px, pressable chips ${String(result.pressableChips)}`,
        );
        results.push(result);
      }
      all.push(...results);
      console.log(
        `\n### ${variant}, ${throttle === 1 ? 'native speed' : `${String(throttle)}x CPU throttling`} (${String(RUNS)} runs, ${results[0].browser})\n`,
      );
      console.log(summary(results));
      console.log('');
    }
  }
  const out = join(WORK, `results-${new Date().toISOString().replaceAll(':', '-')}.json`);
  writeFileSync(out, JSON.stringify(all, null, 2));
  console.log(`raw results: ${out}`);
} finally {
  await server.close();
}
