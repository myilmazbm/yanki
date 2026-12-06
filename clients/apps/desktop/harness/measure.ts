// The desktop measurement tool (docs/m4-plan.md §1.3 exit line 7, §6): the two desktop budgets, with the conditions
// a later run needs to be compared with this one written next to the numbers by the tool itself.
//   DESKTOP_OUT=<scratch folder> node harness/measure.ts [--runs 5] [--recorded]
// on processors 0-23 like every harness run. It starts its own node (rig.ts: the product node, a seeded LocalDB
// database, loopback only), signs a seeded user into a fresh profile of the shell's test build, warms it with one
// uncounted start, then takes five warm starts (process spawn to the first painted message row, window hidden; the
// median is the number) and one run that shows the window off-screen without focus after its first paint, opens five
// conversations and reads the memory of the shell's process tree (the sum of private working sets is the number; the
// working-set sum and private bytes are written beside it). The output says which window state each number was
// taken in. The recorded measurement uses this test build (the lead's decision on exit line 7). Before and after
// every start it samples the machine (processor busy, available memory, the busiest other processes by name), so a
// run made while something else ran says so. Output: <DESKTOP_OUT>/measure/desktop-budgets-<time>.json and a summary.
// Without `--recorded` the output is marked diagnostic (the pilot week runs on this machine until 2026-12-10).
import './ts-resolve.ts';
import { createHash } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { mkdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { cpus, release, totalmem, version } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { desktopRoot, dir, outRoot, shellExe } from './lib.ts';

const LIMIT_START_MS = 1000;
const LIMIT_MEMORY_MB = 300;

const argv = process.argv.slice(2);
const runs = Number(argv[argv.indexOf('--runs') + 1] ?? '5') || 5;
const recorded = argv.includes('--recorded');
const out = outRoot();
process.env.YANKIE2E_WORK ??= join(out, 'e2e-work');
const { startRig } = await import('./rig.ts');
const { measureBudgets, powershell } = await import('./budgets.ts');

interface Sample {
  readonly phase: string;
  readonly at: string;
  readonly cpuBusyPercent: number;
  readonly availableMB: number;
  readonly busiest: { name: string; cpuPercent: number }[];
}

/** The machine now: processor busy, available memory, the five busiest processes by name (read-only counters). */
async function sample(phase: string): Promise<Sample> {
  const text = await powershell(
    [
      '$c = (Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name=\'_Total\'").PercentProcessorTime',
      '$m = (Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory).AvailableMBytes',
      "$p = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process | Where-Object { $_.Name -ne '_Total' -and $_.Name -ne 'Idle' } | Sort-Object PercentProcessorTime -Descending | Select-Object -First 5 Name,PercentProcessorTime",
      '@{ c = $c; m = $m; p = @($p) } | ConvertTo-Json -Compress -Depth 3',
    ].join('; '),
  );
  const parsed = JSON.parse(text) as {
    c: number;
    m: number;
    p: { Name: string; PercentProcessorTime: number }[];
  };
  const logical = cpus().length;
  return {
    phase,
    at: new Date().toISOString(),
    cpuBusyPercent: parsed.c,
    availableMB: parsed.m,
    // The counter is per processor: 100 is one processor busy; shown as a share of the machine.
    busiest: parsed.p.map((p) => ({
      name: p.Name.replace(/#\d+$/, ''),
      cpuPercent: +(p.PercentProcessorTime / logical).toFixed(1),
    })),
  };
}

function git(args: string[]): string {
  try {
    return execFileSync('git', args, { cwd: desktopRoot, encoding: 'utf8' }).trim();
  } catch {
    return '';
  }
}

async function affinity(): Promise<string> {
  const text = await powershell(`(Get-Process -Id ${String(process.pid)}).ProcessorAffinity`);
  const mask = BigInt(text.trim() || '0');
  return `0x${mask.toString(16)}`;
}

const exe = readFileSync(shellExe);
const cargo = readFileSync(join(desktopRoot, 'src-tauri', 'Cargo.toml'), 'utf8');
const conditions: Record<string, unknown> = {
  recorded,
  note: recorded
    ? 'recorded run'
    : 'diagnostic: not a recorded measurement (the machine is shared; see the samples)',
  startedAt: new Date().toISOString(),
  commit: git(['rev-parse', 'HEAD']),
  uncommittedChanges: git(['status', '--porcelain']) !== '',
  build: {
    kind: 'test build (cargo feature test-run, release profile; target/test-run)',
    version: /^version = "([^"]+)"/m.exec(cargo)?.[1],
    sha256: createHash('sha256').update(exe).digest('hex'),
    builtAt: statSync(shellExe).mtime.toISOString(),
    differsFromProduct:
      'test switches (data folder under the run, in-memory registry in place of the policy key reads, recorded notifications and links), a DevTools debugging port opened on every start (--test-debug-port; the harness attaches through it after the first paint to read the time and to open the conversations), one more page script that times the first row (main.rs TEST_MEASURE_SCRIPT), log lines with addresses; the window is started with --test-hidden, so the shell does not show it at the first paint as the product does (for memory the harness shows it afterwards, off-screen, see window). None of these differences is quantified by this tool. The product build is not used: it is never started on this machine and has no port to drive it.',
  },
  window: {
    start:
      'hidden (--test-hidden): the product state until the first paint; WebView2 paints, the host window is not shown, so presenting to a shown window is not part of the measured time',
    memory:
      'filled in after the run: shown off-screen without focus (after the first paint, outside the timed interval, through a second instance: --test-bounds off every screen, then --test-show, which shows without activation), or hidden with the reason',
  },
  machine: {
    cpuModel: cpus()[0]?.model,
    logicalProcessors: cpus().length,
    memoryGB: Math.round(totalmem() / 2 ** 30),
    os: `${version()} ${release()}`,
    harnessAffinity: await affinity(),
    node: process.version,
  },
  server:
    'the product node (yanki.exe, roles api,worker,search) on loopback, its own LocalDB instance, 20 seeded users, 3000 messages',
  definitions: {
    start: `process spawn to the first message row painted (two animation frames after it entered the document), warm profile, median of ${String(runs)} (limit ${String(LIMIT_START_MS)} ms)`,
    memory: `sum of private working sets of the shell's process tree (WebView2's processes are its children) after five conversations were opened (limit ${String(LIMIT_MEMORY_MB)} MB); working-set sum and private bytes beside it`,
  },
};

const samples: Sample[] = [await sample('before the run')];
const log = (line: string) => {
  console.info(line);
};
const rig = await startRig(log);
let result: Record<string, unknown>;
try {
  result = await measureBudgets(
    { rig, out: dir('measure'), log },
    {
      runs,
      around: async (phase) => {
        samples.push(await sample(phase));
        // The sample's own PowerShell is gone before a start is timed.
        if (phase.endsWith(':before')) await sleep(2000);
      },
    },
  );
} finally {
  await rig.stop();
}
samples.push(await sample('after the run'));

const memory = result.memory as Record<string, unknown>;
const medians = result.median as Record<string, number>;
conditions.rendering = {
  gpuCompositing: memory.gpuCompositing,
  meaning:
    memory.gpuCompositing === 'enabled'
      ? 'hardware'
      : `software or partial (${String(memory.gpuCompositing)})`,
  devices: memory.gpuDevices,
};
conditions.webview2 = memory.webview2;
const memoryWindow = memory.window as {
  state: string;
  reason?: string;
  visibilityState?: string;
  probe?: unknown;
};
const startVisibility = [
  ...new Set((result.warm as { visibility: string }[]).map((w) => w.visibility)),
].join('/');
conditions.window = {
  start: `${String((conditions.window as Record<string, string>).start)}; the page said visibilityState=${startVisibility} at the first row`,
  memory: {
    state: memoryWindow.state,
    ...(memoryWindow.reason === undefined ? {} : { reason: memoryWindow.reason }),
    how: 'after the first paint, outside the timed interval, through a second instance: --test-bounds off every screen, then --test-show (shown without activation); the shell probe says shown and foreground',
    visibilityState: memoryWindow.visibilityState,
    probe: memoryWindow.probe,
  },
};
const verdict = {
  startWindow: 'hidden',
  memoryWindow: memoryWindow.state,
  startMedianMs: medians.warmSpawnToPaint,
  startWithinLimit: (medians.warmSpawnToPaint ?? Infinity) <= LIMIT_START_MS,
  memoryPrivateWorkingSetMB: memory.privateWorkingSetMB,
  memoryWithinLimit: (memory.privateWorkingSetMB as number) <= LIMIT_MEMORY_MB,
  workingSetMB: memory.workingSetMB,
  privateBytesMB: memory.privateBytesMB,
};
const report = { verdict, conditions, samples, result };
const folder = join(out, 'measure');
mkdirSync(folder, { recursive: true });
const file = join(folder, `desktop-budgets-${new Date().toISOString().replace(/[:.]/g, '-')}.json`);
writeFileSync(file, JSON.stringify(report, null, 2));
const busiest = samples
  .flatMap((s) => s.busiest)
  .filter((p) => !/^(powershell|WmiPrvSE)$/i.test(p.name))
  .sort((a, b) => b.cpuPercent - a.cpuPercent)[0];
console.info(
  [
    `${recorded ? 'Recorded' : 'Diagnostic'} desktop budgets (${String(conditions.commit).slice(0, 10)}, test build ${String((conditions.build as Record<string, unknown>).version)}):`,
    `  start, median of ${String(runs)} warm, window hidden: ${String(verdict.startMedianMs)} ms (limit ${String(LIMIT_START_MS)}); runs ${JSON.stringify((result.warm as { spawnToPaintMs: number }[]).map((w) => w.spawnToPaintMs))}`,
    `  memory window: ${memoryWindow.state}${memoryWindow.reason === undefined ? '' : ` (${memoryWindow.reason})`}, page visibilityState=${String(memoryWindow.visibilityState)}`,
    `  memory after five conversations: private working sets ${String(verdict.memoryPrivateWorkingSetMB)} MB (limit ${String(LIMIT_MEMORY_MB)}), working sets ${String(verdict.workingSetMB)} MB, private bytes ${String(verdict.privateBytesMB)} MB, ${String(memory.processes)} processes`,
    `  rendering: ${String((conditions.rendering as Record<string, unknown>).meaning)}; WebView2 ${String(memory.webview2)}`,
    `  machine: ${String(cpus().length)} logical processors, harness affinity ${String((conditions.machine as Record<string, unknown>).harnessAffinity)}; processor busy ${samples.map((s) => s.cpuBusyPercent).join('/')} %; busiest other process ${busiest === undefined ? '-' : `${busiest.name} ${String(busiest.cpuPercent)} %`}`,
    `  written: ${file}`,
  ].join('\n'),
);
process.exit(0);
