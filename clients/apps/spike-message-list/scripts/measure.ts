// Spike C measurement. Builds the harness page, serves it on localhost and drives an installed
// Microsoft Edge (playwright-core, channel "msedge"; nothing is downloaded) through the
// scenarios in docs/spike-c-message-list.md, once at native speed and once with 4x CPU
// throttling. Never run in CI: runners are noisy and have no GPU.
//
//   pnpm --filter @yanki/spike-message-list run measure [-- --runs 3 --query "overscan=400"]
//
// Prints a Markdown table and writes the raw numbers as JSON to the OS temp directory.

import { writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { chromium } from 'playwright-core';
import type { BrowserContext, CDPSession, Page } from 'playwright-core';
import { build, preview } from 'vite';
import type { FrameRecording } from '../src/frames.ts';
import type { PositionTrace, SpikeApi } from '../src/main.tsx';

const packageRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const FRAME_60 = 1000 / 60;
/** Interval up to which a frame counts as on budget (16.7 ms plus vsync jitter). */
const ON_BUDGET_MS = 20;
const TWO_FRAMES_MS = 36.7;
/** Fast continuous scrolling, px/s, one step per virtual 60 Hz frame. */
const SCROLL_SPEED = 5000;
/** Full-HD office monitor, 100 % scaling. */
const VIEWPORT = { width: 1920, height: 1080 };

const { values: args } = parseArgs({
  options: {
    runs: { type: 'string', default: '3' },
    query: { type: 'string', default: '' },
    modes: { type: 'string', default: 'native,4x' },
    label: { type: 'string', default: 'baseline' },
    // Sample the renderer's main thread with the V8 CPU profiler while the list mounts and
    // print the functions with the most self time.
    'profile-mount': { type: 'boolean', default: false },
  },
});
const runs = Number(args.runs);
const modes = args.modes.split(',').map((m) => (m === '4x' ? 4 : 1));

interface FrameStats {
  frames: number;
  durationMs: number;
  median: number;
  p95: number;
  p99: number;
  overBudgetPct: number;
  overTwoFramesPct: number;
  longest: number;
  delivered60Pct: number;
  maxDomNodes: number;
  maxRows: number;
  maxJumpPx: number;
  jumpFrames: number;
  jumps: FrameRecording['jumps'];
  longFrames: FrameRecording['longFrames'];
}

function percentile(sorted: readonly number[], p: number): number {
  if (sorted.length === 0) return 0;
  const index = Math.min(sorted.length - 1, Math.ceil((p / 100) * sorted.length) - 1);
  return sorted[Math.max(0, index)] ?? 0;
}

function frameStats(recording: FrameRecording): FrameStats {
  const intervals: number[] = [];
  for (let i = 1; i < recording.stamps.length; i++) {
    intervals.push((recording.stamps[i] ?? 0) - (recording.stamps[i - 1] ?? 0));
  }
  const sorted = [...intervals].sort((a, b) => a - b);
  const durationMs = intervals.reduce((a, b) => a + b, 0);
  let dropped = 0;
  for (const d of intervals) dropped += Math.max(0, Math.round(d / FRAME_60) - 1);
  const slots = durationMs / FRAME_60;
  const share = (limit: number): number =>
    intervals.length === 0
      ? 0
      : (100 * intervals.filter((d) => d > limit).length) / intervals.length;
  return {
    frames: intervals.length,
    durationMs,
    median: percentile(sorted, 50),
    p95: percentile(sorted, 95),
    p99: percentile(sorted, 99),
    overBudgetPct: share(ON_BUDGET_MS),
    overTwoFramesPct: share(TWO_FRAMES_MS),
    longest: sorted.at(-1) ?? 0,
    delivered60Pct: slots === 0 ? 100 : 100 * (1 - Math.min(dropped, slots) / slots),
    maxDomNodes: recording.maxDomNodes,
    maxRows: recording.maxRows,
    maxJumpPx: recording.maxJumpPx,
    jumpFrames: recording.jumpFrames,
    jumps: recording.jumps,
    longFrames: recording.longFrames,
  };
}

interface ScenarioResult {
  name: string;
  frames: FrameStats;
  /** Operation-level results (jumps, prepends, appends). */
  operations?: { settleMs: number | null; maxShift: number | null; ok: boolean }[];
  pxPerSecond?: number;
  prepends?: number;
  prependTimes?: number[];
}

interface RunResult {
  mode: string;
  gpu: string[];
  run: number;
  viewport: ReturnType<SpikeApi['viewport']>;
  generateMs: number;
  firstRenderMs: number;
  heapAfterGenerateMb: number;
  heapAfterMountMb: number;
  mountProfile?: string[];
  scenarios: ScenarioResult[];
}

function sleep(ms: number): Promise<void> {
  return new Promise((r) => setTimeout(r, ms));
}

/** Feature status lines from edge://gpu, to prove compositing and raster ran on the GPU. */
async function gpuStatus(context: BrowserContext): Promise<string[]> {
  const page = await context.newPage();
  try {
    await page.goto('edge://gpu');
    // The page fills in once the GPU process has reported; until then it shows defaults.
    await sleep(3000);
    const text = await page.evaluate(
      () => document.querySelector('info-view')?.shadowRoot?.textContent ?? '',
    );
    return [
      /\*\s+Compositing:[^*]*/,
      /\*\s+Rasterization:[^*]*/,
      /GL_RENDERER\s*:\s*ANGLE \([^)]*\)/,
    ]
      .map((pattern) => pattern.exec(text)?.[0] ?? `${pattern.source}: ?`)
      .map((line) => line.replace(/\s+/g, ' ').replace(/^\* /, '').trim());
  } finally {
    await page.close();
  }
}

interface ProfileNode {
  id: number;
  callFrame: { functionName: string; url: string; lineNumber: number };
}

/** Top self-time entries of a V8 CPU profile, as "ms  function  file:line". */
function topSelfTime(
  profile: { nodes: ProfileNode[]; samples?: number[]; timeDeltas?: number[] },
  count: number,
): string[] {
  const byNode = new Map(profile.nodes.map((n) => [n.id, n]));
  const self = new Map<string, number>();
  const samples = profile.samples ?? [];
  const deltas = profile.timeDeltas ?? [];
  for (let i = 0; i < samples.length; i++) {
    const node = byNode.get(samples[i] ?? -1);
    if (node === undefined) continue;
    const { functionName, url, lineNumber } = node.callFrame;
    const key = `${functionName || '(anonymous)'}  ${url.split('/').pop() ?? ''}:${String(lineNumber + 1)}`;
    self.set(key, (self.get(key) ?? 0) + (deltas[i] ?? 0) / 1000);
  }
  return [...self.entries()]
    .sort((a, b) => b[1] - a[1])
    .slice(0, count)
    .map(([key, ms]) => `${ms.toFixed(1).padStart(7)} ms  ${key}`);
}

async function heapMb(cdp: CDPSession): Promise<number> {
  await cdp.send('HeapProfiler.collectGarbage');
  const usage = await cdp.send('Runtime.getHeapUsage');
  return usage.usedSize / 2 ** 20;
}

async function frames<T>(
  page: Page,
  body: () => Promise<T>,
): Promise<{ stats: FrameStats; value: T }> {
  await page.evaluate(() => {
    window.spike.startFrames();
  });
  const value = await body();
  const recording = await page.evaluate(() => window.spike.stopFrames());
  return { stats: frameStats(recording), value };
}

function op(trace: PositionTrace): {
  settleMs: number | null;
  maxShift: number | null;
  ok: boolean;
} {
  // Infinity does not survive JSON; null means "never settled" / "row vanished".
  return {
    settleMs: Number.isFinite(trace.settleMs) ? trace.settleMs : null,
    maxShift: Number.isFinite(trace.maxShift) ? trace.maxShift : null,
    ok: trace.ok,
  };
}

async function scrollScenario(
  page: Page,
  name: string,
  direction: number,
): Promise<ScenarioResult> {
  await page.evaluate(() => window.spike.scrolled());
  const recording = await page.evaluate(
    async ([speed, ms]) => window.spike.recordScroll(speed, ms),
    [direction * SCROLL_SPEED, 6000] as const,
  );
  const stats = frameStats(recording);
  const px = await page.evaluate(() => window.spike.scrolled());
  return { name, frames: stats, pxPerSecond: px / (stats.durationMs / 1000) };
}

async function runOnce(baseUrl: string, throttle: number, run: number): Promise<RunResult> {
  const browser = await chromium.launch({
    channel: 'msedge',
    // New headless (Playwright's default for Chromium channels) with GPU compositing. The
    // frame clock is not tied to a display: on a remote-desktop session the desktop composes
    // at about 32 Hz and would cap a headed window there. Without the frame-rate limit the
    // browser produces frames back to back, so an interval above 16.7 ms means the frame's own
    // work did not fit (docs/spike-c-message-list.md, section 2).
    headless: true,
    args: ['--disable-gpu-vsync', '--disable-frame-rate-limit'],
  });
  try {
    const context = await browser.newContext({ viewport: VIEWPORT, deviceScaleFactor: 1 });
    const gpu = await gpuStatus(context);
    const page = await context.newPage();
    page.on('pageerror', (error) => {
      console.error(`page error: ${error.message}`);
    });
    page.on('crash', () => {
      console.error('renderer crashed');
    });
    page.on('console', (message) => {
      if (message.type() === 'error' || message.type() === 'warning') {
        console.error(`console ${message.type()}: ${message.text()}`);
      }
    });
    const cdp = await context.newCDPSession(page);
    await cdp.send('Emulation.setCPUThrottlingRate', { rate: throttle });
    await page.goto(baseUrl);
    await page.waitForFunction(() => 'spike' in window);
    const generateMs = await page.evaluate(() => window.spike.generateMs);
    const heapAfterGenerateMb = await heapMb(cdp);
    if (args['profile-mount']) {
      await cdp.send('Profiler.enable');
      await cdp.send('Profiler.setSamplingInterval', { interval: 100 });
      await cdp.send('Profiler.start');
    }
    const firstRenderMs = await page.evaluate(() => window.spike.mount());
    console.info(`  first render ${firstRenderMs.toFixed(1)} ms`);
    const mountProfile = args['profile-mount']
      ? topSelfTime((await cdp.send('Profiler.stop')).profile, 15)
      : undefined;
    await sleep(1000);
    const heapAfterMountMb = await heapMb(cdp);
    const viewport = await page.evaluate(() => window.spike.viewport());

    const scenarios: ScenarioResult[] = [];
    scenarios.push(await scrollScenario(page, 'S1 scroll up', -1));

    const range = await page.evaluate(() => window.spike.loadedRange());
    const span = range.lastSeq - range.firstSeq;
    await page.evaluate(
      async (seq) => window.spike.jumpToSeq(seq),
      range.firstSeq + Math.min(2000, Math.floor(span / 2)),
    );
    scenarios.push(await scrollScenario(page, 'S2 scroll down', 1));

    const fractions = [0.05, 0.93, 0.31, 0.77, 0.12, 0.58, 0.99, 0.02, 0.45, 0.86];
    const jumps = await frames(page, async () => {
      const out: PositionTrace[] = [];
      for (const f of fractions) {
        const seq = range.firstSeq + Math.floor(f * span);
        out.push(await page.evaluate(async (s) => window.spike.jumpToSeq(s), seq));
      }
      return out;
    });
    scenarios.push({ name: 'S3 jump', frames: jumps.stats, operations: jumps.value.map(op) });

    await page.evaluate(async () => window.spike.jumpToStart());
    const prepends = await frames(page, async () => {
      const out: PositionTrace[] = [];
      for (let i = 0; i < 5; i++)
        out.push(await page.evaluate(async () => window.spike.prependStationary()));
      return out;
    });
    scenarios.push({
      name: 'S4a prepend, still',
      frames: prepends.stats,
      operations: prepends.value.map(op),
    });

    await page.evaluate(async () => {
      window.spike.setAutoPrepend(true);
      await window.spike.jumpToStart();
    });
    const before = await page.evaluate(() => window.spike.prepends());
    const s4b = await scrollScenario(page, 'S4b prepend while scrolling up', -1);
    s4b.prepends = (await page.evaluate(() => window.spike.prepends())) - before;
    s4b.prependTimes = await page.evaluate(() => window.spike.prependTimes().slice(-20));
    await page.evaluate(() => {
      window.spike.setAutoPrepend(false);
    });
    scenarios.push(s4b);

    await page.evaluate(async () => window.spike.jumpToEnd());
    const bottom = await frames(page, async () => {
      const out: PositionTrace[] = [];
      for (let i = 0; i < 15; i++)
        out.push(await page.evaluate(async () => window.spike.appendAtBottom()));
      return out;
    });
    scenarios.push({
      name: 'S5a append at bottom',
      frames: bottom.stats,
      operations: bottom.value.map(op),
    });

    const end = await page.evaluate(() => window.spike.loadedRange());
    await page.evaluate(async (seq) => window.spike.jumpToSeq(seq), end.lastSeq - 300);
    const up = await frames(page, async () => {
      const out: PositionTrace[] = [];
      for (let i = 0; i < 15; i++)
        out.push(await page.evaluate(async () => window.spike.appendScrolledUp()));
      return out;
    });
    scenarios.push({
      name: 'S5b append scrolled up',
      frames: up.stats,
      operations: up.value.map(op),
    });

    return {
      mode: throttle === 1 ? 'native' : `${String(throttle)}x`,
      gpu,
      run,
      viewport,
      generateMs,
      firstRenderMs,
      ...(mountProfile === undefined ? {} : { mountProfile }),
      heapAfterGenerateMb,
      heapAfterMountMb,
      scenarios,
    };
  } finally {
    await browser.close();
  }
}

function fmt(value: number, digits = 1): string {
  return value.toFixed(digits);
}

function spread(values: readonly number[], digits = 1): string {
  const sorted = [...values].sort((a, b) => a - b);
  const median = sorted[Math.floor(sorted.length / 2)] ?? 0;
  if (sorted.length < 2) return fmt(median, digits);
  return `${fmt(median, digits)} (${fmt(sorted[0] ?? 0, digits)}–${fmt(sorted.at(-1) ?? 0, digits)})`;
}

function report(results: readonly RunResult[]): string {
  const lines: string[] = [];
  for (const mode of [...new Set(results.map((r) => r.mode))]) {
    const rs = results.filter((r) => r.mode === mode);
    lines.push(`\n### ${mode} (${String(rs.length)} runs, median (min–max))\n`);
    lines.push(
      `first render ${spread(rs.map((r) => r.firstRenderMs))} ms; generate ${spread(
        rs.map((r) => r.generateMs),
        0,
      )} ms; ` +
        `heap after generate ${spread(rs.map((r) => r.heapAfterGenerateMb))} MB, after mount ${spread(rs.map((r) => r.heapAfterMountMb))} MB\n`,
    );
    lines.push(
      '| scenario | frames | median | p95 | p99 | >16.7 % | >33 % | longest | 60 Hz delivered % | DOM nodes | rows | ops |',
    );
    lines.push('|---|---|---|---|---|---|---|---|---|---|---|---|');
    const names = rs[0]?.scenarios.map((s) => s.name) ?? [];
    for (const name of names) {
      const ss = rs
        .map((r) => r.scenarios.find((s) => s.name === name))
        .filter((s) => s !== undefined);
      const f = ss.map((s) => s.frames);
      let ops = '';
      const first = ss[0];
      if (first?.operations !== undefined) {
        const all = ss.flatMap((s) => s.operations ?? []);
        const settle = all.map((o) => o.settleMs ?? Number.POSITIVE_INFINITY);
        const shift = all.map((o) => o.maxShift ?? Number.POSITIVE_INFINITY);
        ops =
          `ok ${String(all.filter((o) => o.ok).length)}/${String(all.length)}, ` +
          `settle max ${fmt(Math.max(...settle))} ms, shift max ${fmt(Math.max(...shift))} px`;
      }
      if (first?.pxPerSecond !== undefined) {
        ops +=
          `${ops ? ', ' : ''}jump max ${fmt(Math.max(...f.map((x) => x.maxJumpPx)))} px, ` +
          `jump frames ${f.map((x) => String(x.jumpFrames)).join('/')}, ` +
          `scrollTop moved ${fmt(Math.min(...ss.map((s) => s.pxPerSecond ?? 0)), 0)} px/s min`;
      }
      if (first?.prepends !== undefined)
        ops += `, prepends ${ss.map((s) => String(s.prepends ?? 0)).join('/')}`;
      lines.push(
        `| ${name} | ${spread(
          f.map((x) => x.frames),
          0,
        )} | ${spread(f.map((x) => x.median))} | ${spread(f.map((x) => x.p95))} | ` +
          `${spread(f.map((x) => x.p99))} | ${spread(
            f.map((x) => x.overBudgetPct),
            2,
          )} | ${spread(
            f.map((x) => x.overTwoFramesPct),
            2,
          )} | ` +
          `${spread(f.map((x) => x.longest))} | ${spread(
            f.map((x) => x.delivered60Pct),
            2,
          )} | ${spread(
            f.map((x) => x.maxDomNodes),
            0,
          )} | ` +
          `${spread(
            f.map((x) => x.maxRows),
            0,
          )} | ${ops} |`,
      );
    }
  }
  return lines.join('\n');
}

async function main(): Promise<void> {
  await build({ root: packageRoot, logLevel: 'warn' });
  const server = await preview({ root: packageRoot, preview: { host: '127.0.0.1', port: 4317 } });
  try {
    const address = server.resolvedUrls?.local[0];
    if (address === undefined) throw new Error('preview server has no address');
    const url = `${address}${args.query ? `?${args.query}` : ''}`;
    const results: RunResult[] = [];
    for (let run = 1; run <= runs; run++) {
      for (const throttle of modes) {
        console.info(`run ${String(run)} throttle ${String(throttle)}x ...`);
        results.push(await runOnce(url, throttle, run));
      }
    }
    const out = join(tmpdir(), `spike-c-${args.label}-${String(Date.now())}.json`);
    writeFileSync(out, JSON.stringify({ query: args.query, results }, null, 2));
    console.info(`\n## ${args.label}${args.query ? ` (${args.query})` : ''}`);
    console.info(report(results));
    for (const r of results) {
      if (r.mountProfile !== undefined) {
        console.info(`\nmount profile, ${r.mode} run ${String(r.run)} (self time):`);
        console.info(r.mountProfile.join('\n'));
      }
    }
    console.info(`\nraw: ${out}`);
  } finally {
    await new Promise<void>((r) => {
      server.httpServer.close(() => {
        r();
      });
    });
  }
}

await main();
