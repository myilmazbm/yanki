// The machine while a measurement runs: processor busy, available memory and the busiest processes, every few seconds,
// split into ours and everyone else's. "Ours" is decided by process id, not by image name: the processes the run
// started (this harness and everything below it: browsers, the shell and its WebView2, PowerShell queries; the rig's
// node, media node and LiveKit by the ids the run's state file holds, with what they started) and the run's own LocalDB
// instance. An Edge, node, PowerShell or SQL Server of anyone else counts as theirs. The record names nobody else's
// process; the raw file keeps the names for the validity rule (README, the valid run).
import { cpus } from 'node:os';
import { readState } from '../../../web/e2e/rig/run-state.ts';
import { powershell } from '../budgets.ts';

/**
 * Processes no run starts but the sampler itself drives, counted as ours by image name (without `.exe`): the WMI
 * provider host answers the sampler's own CIM queries every ten seconds (and the memory reads' process tree). It also
 * serves anyone else's WMI queries, so this is the one place where outside load can still be counted as ours.
 */
const DRIVEN_BY_US = new Set(['WmiPrvSE']);

/** What the run started: root process ids (each with all its descendants) and its LocalDB instance's name. */
export interface OurRoots {
  readonly pids: readonly number[];
  readonly localDbInstance?: string | undefined;
}

/** This harness and the rig's processes of `runDir` (its state file), read anew at each sample. */
export function rigRoots(runDir: string | undefined): () => OurRoots {
  return () => {
    const state = runDir === undefined ? null : readState(runDir);
    const pids = [
      process.pid,
      state?.nodePid,
      state?.testNodePid,
      state?.liveKitPid,
      state?.mediaNodePid,
    ].filter((p): p is number => typeof p === 'number' && p > 0);
    return { pids, localDbInstance: state?.instance };
  };
}

export interface MachineSample {
  readonly at: number;
  readonly busyPercent: number;
  readonly availableMB: number;
  /** Logical processors used by our processes together. */
  readonly oursProcessors: number;
  /** Logical processors used by everyone else's processes together. */
  readonly othersProcessors: number;
  /** Everyone else's busiest processes (name, logical processors), at most five. */
  readonly othersBusiest: readonly { name: string; processors: number }[];
  /** How many processes counted as ours in this sample (by id: the roots and their descendants). */
  readonly oursCount?: number;
}

interface Row {
  readonly Name: string;
  readonly IDProcess: number;
  readonly CreatingProcessID: number;
  readonly PercentProcessorTime: number;
}

/** The ids of `roots` and of every process below them in this snapshot (by each process's creator). */
export function descendants(rows: readonly Row[], roots: readonly number[]): Set<number> {
  const children = new Map<number, number[]>();
  for (const r of rows) {
    if (r.CreatingProcessID === r.IDProcess) continue;
    const list = children.get(r.CreatingProcessID) ?? [];
    list.push(r.IDProcess);
    children.set(r.CreatingProcessID, list);
  }
  const out = new Set<number>();
  const queue = roots.filter((p) => p > 0);
  for (let pid = queue.pop(); pid !== undefined; pid = queue.pop()) {
    if (out.has(pid)) continue;
    out.add(pid);
    queue.push(...(children.get(pid) ?? []));
  }
  return out;
}

/** An instance name safe to put into a WMI filter (the rig's are `YankiWebE2E-<run id>`). */
const SAFE_INSTANCE = /^[A-Za-z0-9_-]+$/;

export async function sampleMachine(
  roots: OurRoots = { pids: [process.pid] },
): Promise<MachineSample> {
  const instance =
    roots.localDbInstance !== undefined && SAFE_INSTANCE.test(roots.localDbInstance)
      ? roots.localDbInstance
      : undefined;
  // The run's LocalDB engine: the sqlservr.exe whose command line names the instance's own folder (`...\Instances\
  // <name>\`). Only the process id comes back; no command line leaves PowerShell.
  const localDb =
    instance === undefined
      ? '$l = @()'
      : `$l = @(Get-CimInstance Win32_Process -Filter "Name='sqlservr.exe'" | Where-Object { $_.CommandLine -like '*\\Instances\\${instance}\\*' } | ForEach-Object { $_.ProcessId })`;
  const text = await powershell(
    [
      '$c = (Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name=\'_Total\'").PercentProcessorTime',
      '$m = (Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory).AvailableMBytes',
      "$p = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process | Where-Object { $_.Name -ne '_Total' -and $_.Name -ne 'Idle' } | Select-Object Name,IDProcess,CreatingProcessID,PercentProcessorTime",
      localDb,
      '@{ c = $c; m = $m; p = @($p); l = $l } | ConvertTo-Json -Compress -Depth 3',
    ].join('; '),
  );
  const parsed = JSON.parse(text) as { c: number; m: number; p: Row[]; l: number[] | null };
  const ourIds = descendants(parsed.p, [...roots.pids, ...(parsed.l ?? [])]);
  let ours = 0;
  const others = new Map<string, number>();
  for (const p of parsed.p) {
    if (p.PercentProcessorTime <= 0) continue;
    const name = p.Name.replace(/#\d+$/, '');
    // The counter is per processor: 100 is one logical processor busy.
    const used = p.PercentProcessorTime / 100;
    if (ourIds.has(p.IDProcess) || DRIVEN_BY_US.has(name)) ours += used;
    else others.set(name, (others.get(name) ?? 0) + used);
  }
  const othersList = [...others.entries()].sort((a, b) => b[1] - a[1]);
  const round = (v: number) => Math.round(v * 100) / 100;
  return {
    at: Date.now(),
    busyPercent: parsed.c,
    availableMB: parsed.m,
    oursProcessors: round(ours),
    othersProcessors: round(othersList.reduce((a, [, v]) => a + v, 0)),
    othersBusiest: othersList.slice(0, 5).map(([name, v]) => ({ name, processors: round(v) })),
    oursCount: parsed.p.filter((p) => ourIds.has(p.IDProcess)).length,
  };
}

/** Samples the machine every `everyMs` until stopped; the samples so far are always readable. */
export function machineSampler(
  roots: () => OurRoots,
  everyMs = 10_000,
): {
  readonly samples: MachineSample[];
  stop(): Promise<void>;
} {
  const samples: MachineSample[] = [];
  const state = { running: true };
  // Read through a call: the loop's own narrowing would take it for constant.
  const going = () => state.running;
  const loop = (async () => {
    while (going()) {
      try {
        samples.push(await sampleMachine(roots()));
      } catch {
        // A failed read is a missing sample, not a failed run.
      }
      const until = Date.now() + everyMs;
      while (going() && Date.now() < until) await new Promise((ok) => setTimeout(ok, 250));
    }
  })();
  return {
    samples,
    async stop() {
      state.running = false;
      await loop;
    },
  };
}

/**
 * Everyone else's processes together at this many logical processors or more make a sample disturbed (an eighth of
 * this machine's 32). One processor, the first rule, marked 45 % of the first run's samples: the owner's virtual
 * machines and the system's services use one to two processors all the time (README, the valid run). The runs of
 * 2026-12-20 split ours from theirs by image name (docs/m5-measurements.md section 4 says what that hides); by process
 * id since.
 */
export const DISTURBED_PROCESSORS = 4;

/** The validity rule of a run (README, the valid run): the disturbed samples. */
export function disturbed(samples: readonly MachineSample[]): MachineSample[] {
  return samples.filter((s) => s.othersProcessors >= DISTURBED_PROCESSORS);
}

export const logicalProcessors = (): number => cpus().length;
