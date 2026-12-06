// The two desktop budgets of exit line 7 (docs/m4-plan.md §1.3, §6): start-up, from the process's start to the first
// painted message row (warm start, the median of five), and memory while messaging (the sum of the private working
// sets of the application's process tree after five conversations were opened, with the working-set sum and private
// bytes beside it). Used by the `startup` scenario and by the measurement tool (measure.ts), which adds the conditions.
//
// What "first painted" is here: the shell's test build adds one script to every page of the node (main.rs,
// TEST_MEASURE_SCRIPT) that notes when the first row of the timeline entered the document and, two animation frames
// later, when it was painted. "Process start" is the moment the harness spawned the process (`spawnToPaintMs`); the
// shell's own first log line (`processStartToPaintMs`) is written once its `main` runs, a few milliseconds later.
//
// Window states (the lead's decision on exit line 7): the start is timed with the window hidden, which is the product's
// own state until the first paint. Memory is read with the window shown, as it is while a person messages: after the
// first paint, outside any timed interval, the window is placed off every screen and shown without activation
// (`showOffScreen`), then the five conversations are opened. The result says which state each number was taken in.
import { cpSync, rmSync } from 'node:fs';
import { cpus, totalmem } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { spawn } from 'node:child_process';
import { freePort } from '../../web/e2e/rig/server.ts';
import { attach, expect, median, profileProcesses, withShell } from './lib.ts';
import type { Shell } from './lib.ts';
import { signIn } from './people.ts';
import { conversationsOf } from './rig.ts';
import type { Context } from './scenarios.ts';

const kinds = (shell: Shell, kind: string) => shell.entries().filter((e) => e.kind === kind);

/** Runs PowerShell 5.1 with `script` (read-only queries) and returns its standard output. */
export function powershell(script: string): Promise<string> {
  return new Promise((ok, fail) => {
    const ps = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
      windowsHide: true,
    });
    let text = '';
    ps.stdout.on('data', (d: Buffer) => (text += d.toString()));
    ps.on('error', fail);
    ps.on('exit', () => {
      ok(text);
    });
  });
}

/** A data folder signed in as `ordinal` (the session cookie only), the window placed; nothing else kept. */
export async function signedInTemplate(
  ctx: Context,
  name: string,
  ordinal: number,
): Promise<string> {
  const { rig } = ctx;
  const data = join(ctx.out, name);
  rmSync(data, { recursive: true, force: true });
  const port = await freePort();
  await withShell(
    {
      name,
      data,
      args: ['--test-installed-url', `${rig.front.origin}/`, '--test-debug-port', String(port)],
    },
    async (shell) => {
      await shell.waitFor('bridge.granted');
      const { browser, context } = await attach(port, rig.front.origin);
      await signIn(context, rig, ordinal);
      await shell.second(['--test-bounds', '160,120,1200,800']);
      await shell.waitFor('test.bounds');
      await sleep(1500);
      await browser.close();
    },
  );
  // The address is given on every run; keep the cookie store and the window state, drop caches and site storage.
  for (const sub of ['logs', 'state.json'])
    rmSync(join(data, sub), { recursive: true, force: true });
  return data;
}

function coldCopy(template: string, to: string): void {
  rmSync(to, { recursive: true, force: true });
  cpSync(template, to, {
    recursive: true,
    filter: (src) =>
      !/(Cache|Code Cache|GPUCache|IndexedDB|Service Worker|Local Storage|Session Storage|ShaderCache|GrShaderCache|DawnCache)$/i.test(
        src,
      ) && !/\.tmp$/i.test(src),
  });
}

interface Proc {
  pid: number;
  name: string;
  workingSet: number;
  privateWorkingSet: number;
  privateBytes: number;
}

/**
 * The processes under `rootPid` (itself included), with working set, private working set (what Task Manager shows as
 * an application's memory) and private bytes, from the performance counters.
 */
export async function processTree(rootPid: number): Promise<Proc[]> {
  const out = await powershell(
    [
      '$p = Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name',
      '$f = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process | Select-Object IDProcess,WorkingSet,WorkingSetPrivate,PrivateBytes',
      '@{ p = $p; f = $f } | ConvertTo-Json -Compress -Depth 3',
    ].join('; '),
  );
  const parsed = JSON.parse(out) as {
    p: { ProcessId: number; ParentProcessId: number; Name: string }[];
    f: { IDProcess: number; WorkingSet: number; WorkingSetPrivate: number; PrivateBytes: number }[];
  };
  const children = new Map<number, typeof parsed.p>();
  for (const p of parsed.p) {
    const list = children.get(p.ParentProcessId) ?? [];
    list.push(p);
    children.set(p.ParentProcessId, list);
  }
  const ids: { pid: number; name: string }[] = [];
  const root = parsed.p.find((p) => p.ProcessId === rootPid);
  if (root) ids.push({ pid: root.ProcessId, name: root.Name });
  const walk = (pid: number) => {
    for (const c of children.get(pid) ?? []) {
      if (c.ProcessId === pid) continue;
      ids.push({ pid: c.ProcessId, name: c.Name });
      walk(c.ProcessId);
    }
  };
  walk(rootPid);
  const perf = new Map(parsed.f.map((f) => [f.IDProcess, f]));
  return ids.map(({ pid, name }) => {
    const f = perf.get(pid);
    return {
      pid,
      name,
      workingSet: f?.WorkingSet ?? 0,
      privateWorkingSet: f?.WorkingSetPrivate ?? 0,
      privateBytes: f?.PrivateBytes ?? 0,
    };
  });
}

export interface BudgetOptions {
  /** Warm runs (the median is taken). Default 5. */
  readonly runs?: number;
  /** Also five cold runs (caches and site storage dropped from a signed-in copy). */
  readonly cold?: boolean;
  /** Called before and after each measured run (the measurement tool samples the machine there). */
  readonly around?: (phase: string) => Promise<void>;
}

export interface StartRun {
  readonly spawnToPaintMs: number;
  readonly processStartToPaintMs: number;
  readonly spawnToDomMs: number;
  readonly navToContentMs: number | null;
  readonly visibility: string;
}

/** The window state a memory number was read in. */
export interface WindowState {
  readonly state:
    'shown off-screen without focus' | 'shown off-screen, in the foreground' | 'hidden';
  /** Why the window stayed hidden, when it did. */
  readonly reason?: string;
  /** The shell's own probe after the show: shown, foreground, where. */
  readonly probe?: Record<string, unknown>;
}

/**
 * Shows the window the way a person messaging has it, without disturbing the machine: placed off every screen, then
 * shown through a second instance (`--test-bounds`, `--test-show`, as the `leaving` flow does; the shell shows it
 * without activation), then the shell's probe says whether it is shown and whether it took the foreground. A window
 * that did not show, or took the foreground, is reported as such; the shell is not changed for it.
 */
export async function showOffScreen(shell: Shell): Promise<WindowState> {
  const at = Date.now();
  try {
    await shell.second(['--test-bounds', '20000,20000,1200,800']);
    await shell.waitFor('test.bounds', (e) => e.t >= at, 15_000);
    await shell.second(['--test-show']);
    await shell.waitFor('test.shown', (e) => e.t >= at, 15_000);
    await sleep(500);
    const probeAt = Date.now();
    await shell.second(['--test-probe']);
    const probe = await shell.waitFor('probe', (e) => e.t >= probeAt, 15_000);
    const { visible, foreground, position, size } = probe;
    const seen = { visible, foreground, position, size };
    if (visible !== true)
      return { state: 'hidden', reason: 'the shell did not show the window', probe: seen };
    if (foreground === true)
      // Not expected (the shell shows without activation); said, not hidden again.
      return { state: 'shown off-screen, in the foreground', probe: seen };
    return { state: 'shown off-screen without focus', probe: seen };
  } catch (error) {
    return {
      state: 'hidden',
      reason: `showing it off-screen failed: ${error instanceof Error ? error.message : String(error)}`,
    };
  }
}

/** Start-up and memory, as `docs/m4-plan.md` §6 defines them. */
export async function measureBudgets(
  ctx: Context,
  options: BudgetOptions = {},
): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const ordinal = 4;
  const runs = options.runs ?? 5;
  const conversations = await conversationsOf(rig, ordinal);
  expect(conversations.length >= 5, 'the seeded user has fewer than five conversations');
  const target = `${rig.front.origin}/chat/${conversations[0] ?? ''}`;
  const template = await signedInTemplate(ctx, 'startup-template', ordinal);

  const runOnce = async (name: string, data: string): Promise<StartRun> => {
    const port = await freePort();
    await options.around?.(`${name}:before`);
    const run = await withShell(
      { name, data, args: ['--test-installed-url', target, '--test-debug-port', String(port)] },
      async (shell) => {
        const start = await shell.waitFor('process.start');
        await shell.waitFor('page.first-paint', (e) => e.origin === rig.front.origin, 60_000);
        const { browser, page } = await attach(port, rig.front.origin);
        await page.waitForFunction(
          () =>
            (window as unknown as { __yankiShellTest?: { firstRow?: { paint?: number } } })
              .__yankiShellTest?.firstRow?.paint,
          undefined,
          { timeout: 60_000 },
        );
        const row = await page.evaluate(
          () =>
            (
              window as unknown as {
                __yankiShellTest: { firstRow: { dom: number; paint: number; visibility: string } };
              }
            ).__yankiShellTest.firstRow,
        );
        const nav = kinds(shell, 'nav.start').find((e) => e.origin === rig.front.origin);
        const content = kinds(shell, 'page.content').find((e) => e.origin === rig.front.origin);
        await browser.close();
        return {
          spawnToPaintMs: Math.round(row.paint - shell.spawnedAt),
          processStartToPaintMs: Math.round(row.paint - start.t),
          spawnToDomMs: Math.round(row.dom - shell.spawnedAt),
          navToContentMs: nav && content ? Math.round(content.t - nav.t) : null,
          visibility: row.visibility,
        };
      },
    );
    await options.around?.(`${name}:after`);
    return run;
  };

  const cold: StartRun[] = [];
  const warmData = join(ctx.out, 'startup-warm');
  rmSync(warmData, { recursive: true, force: true });
  if (options.cold === true) {
    for (let i = 0; i < 5; i++) {
      const data = join(ctx.out, `startup-cold-${String(i)}`);
      coldCopy(template, data);
      cold.push(await runOnce(`startup-cold-${String(i)}`, data));
      if (i === 0) cpSync(data, warmData, { recursive: true });
      rmSync(data, { recursive: true, force: true });
    }
  } else {
    // The warm profile: one start from the signed-in copy fills the caches and the local store; not counted.
    coldCopy(template, warmData);
    await runOnce('startup-first', warmData);
  }
  const warm: StartRun[] = [];
  for (let i = 0; i < runs; i++) warm.push(await runOnce(`startup-warm-${String(i)}`, warmData));

  const memPort = await freePort();
  const memory = await withShell(
    {
      name: 'startup-memory',
      data: warmData,
      args: ['--test-installed-url', target, '--test-debug-port', String(memPort)],
    },
    async (shell) => {
      const start = await shell.waitFor('process.start');
      await shell.waitFor('bridge.granted', () => true, 60_000);
      await shell.waitFor('page.first-paint', (e) => e.origin === rig.front.origin, 60_000);
      const windowState = await showOffScreen(shell);
      const { browser, page } = await attach(memPort, rig.front.origin);
      const visibility = await page.evaluate(() => document.visibilityState);
      // Each conversation counts as opened once its own timeline is in: the timeline is keyed by the conversation
      // (Timeline.tsx), so the previous one's feed leaves the document first; its history answer is awaited when the
      // page asks for one (a conversation the local store already holds may not ask).
      const opened: { history: boolean; rows: number }[] = [];
      for (const id of conversations.slice(0, 5)) {
        const path = `/chat/${id}`;
        const previous =
          new URL(page.url()).pathname === path ? null : await page.$('[role="feed"]');
        const history = page
          .waitForResponse(
            (r) => r.url().includes(`/api/v1/conversations/${id}/messages`) && r.ok(),
            { timeout: 10_000 },
          )
          .then(
            () => true,
            () => false,
          );
        await page.evaluate((to) => {
          window.history.pushState({}, '', to);
          dispatchEvent(new PopStateEvent('popstate'));
        }, path);
        if (previous !== null)
          await page.waitForFunction((el) => !el.isConnected, previous, { timeout: 30_000 });
        await page.waitForSelector('[role="feed"] [data-row]', { timeout: 30_000 });
        const asked = await history;
        await sleep(800);
        opened.push({
          history: asked,
          rows: await page.locator('[role="feed"] [data-row]').count(),
        });
      }
      const cdp = await browser.newBrowserCDPSession();
      const gpu = (await cdp.send('SystemInfo.getInfo')) as {
        gpu?: { featureStatus?: Record<string, string>; devices?: { deviceString: string }[] };
      };
      const version = await cdp.send('Browser.getVersion');
      await browser.close();
      await sleep(3000);
      const tree = await processTree(Number(start.pid));
      // Every WebView2 process of this profile must be in the tree (none started outside it, none missed).
      const ofProfile = await profileProcesses(join(warmData, 'WebView2'));
      const inTree = tree.filter((p) => p.name.toLowerCase() === 'msedgewebview2.exe').length;
      const mb = (n: number) => +(n / 1048576).toFixed(1);
      return {
        window: { ...windowState, visibilityState: visibility },
        processes: tree.length,
        opened,
        webview2InTree: inTree,
        webview2OfProfile: ofProfile,
        privateWorkingSetMB: mb(tree.reduce((a, p) => a + p.privateWorkingSet, 0)),
        workingSetMB: mb(tree.reduce((a, p) => a + p.workingSet, 0)),
        privateBytesMB: mb(tree.reduce((a, p) => a + p.privateBytes, 0)),
        byProcess: tree.map((p) => ({
          name: p.name,
          privateWorkingSetMB: mb(p.privateWorkingSet),
          workingSetMB: mb(p.workingSet),
        })),
        gpuCompositing: gpu.gpu?.featureStatus?.gpu_compositing,
        gpuDevices: gpu.gpu?.devices?.map((d) => d.deviceString),
        webview2: version.product,
      };
    },
  );
  rmSync(warmData, { recursive: true, force: true });
  rmSync(template, { recursive: true, force: true });
  expect(
    memory.webview2InTree === memory.webview2OfProfile,
    `the process tree misses WebView2 processes of the profile: ${JSON.stringify(memory)}`,
  );
  return {
    ...(cold.length > 0 ? { cold } : {}),
    warm,
    median: {
      ...(cold.length > 0
        ? {
            coldSpawnToPaint: median(cold.map((c) => c.spawnToPaintMs)),
            coldProcessStartToPaint: median(cold.map((c) => c.processStartToPaintMs)),
          }
        : {}),
      warmSpawnToPaint: median(warm.map((c) => c.spawnToPaintMs)),
      warmProcessStartToPaint: median(warm.map((c) => c.processStartToPaintMs)),
    },
    memory,
    machine: {
      cpus: cpus().length,
      model: cpus()[0]?.model,
      totalGB: Math.round(totalmem() / 2 ** 30),
    },
  };
}
