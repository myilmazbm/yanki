// The machine while a measurement runs: processor busy, available memory and the busiest processes, every few seconds,
// split into ours (the rig's node, media server, LocalDB, browsers, shell, this harness) and everyone else's. The record
// names nobody else's process; the raw file keeps the names for the validity rule (README, the valid run).
import { cpus } from 'node:os';
import { powershell } from '../budgets.ts';

/** Processes of the rig and of the measurement (by image name, without `.exe`). */
const OURS = new Set([
  'msedge',
  'msedgewebview2',
  'yanki',
  'yanki-testnode',
  'livekit-server',
  'node',
  'yanki-desktop',
  'sqlservr',
  'sqlcmd',
  'powershell',
  'conhost',
  'WmiPrvSE',
]);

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
}

export async function sampleMachine(): Promise<MachineSample> {
  const text = await powershell(
    [
      '$c = (Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name=\'_Total\'").PercentProcessorTime',
      '$m = (Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory).AvailableMBytes',
      "$p = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process | Where-Object { $_.Name -ne '_Total' -and $_.Name -ne 'Idle' -and $_.PercentProcessorTime -gt 0 } | Select-Object Name,PercentProcessorTime",
      '@{ c = $c; m = $m; p = @($p) } | ConvertTo-Json -Compress -Depth 3',
    ].join('; '),
  );
  const parsed = JSON.parse(text) as {
    c: number;
    m: number;
    p: { Name: string; PercentProcessorTime: number }[];
  };
  let ours = 0;
  const others = new Map<string, number>();
  for (const p of parsed.p) {
    const name = p.Name.replace(/#\d+$/, '');
    // The counter is per processor: 100 is one logical processor busy.
    const used = p.PercentProcessorTime / 100;
    if (OURS.has(name)) ours += used;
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
  };
}

/** Samples the machine every `everyMs` until stopped; the samples so far are always readable. */
export function machineSampler(everyMs = 10_000): {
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
        samples.push(await sampleMachine());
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
 * machines and the system's services use one to two processors all the time (README, the valid run).
 */
export const DISTURBED_PROCESSORS = 4;

/** The validity rule of a run (README, the valid run): the disturbed samples. */
export function disturbed(samples: readonly MachineSample[]): MachineSample[] {
  return samples.filter((s) => s.othersProcessors >= DISTURBED_PROCESSORS);
}

export const logicalProcessors = (): number => cpus().length;
