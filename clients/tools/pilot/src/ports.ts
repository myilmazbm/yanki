// The pilot's node port and Windows' own claims on ports. Windows hands out its dynamic range
// (`netsh int ipv4 show dynamicport tcp`; 49152-65535 by default) to any program that asks for "a
// free port", and it excludes ranges from binding altogether (`netsh int ipv4 show
// excludedportrange protocol=tcp`). Some exclusions are drawn again at every boot for the machine's
// own virtual networking, mostly inside the dynamic range: a port chosen there may be refused to
// everyone after the next restart (2026-12-09: the week's node, 10013 in Kestrel's bind). Both
// commands only read; nothing here changes a setting.
import { readFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { run } from '../../../apps/web/e2e/rig/run-state.ts';

export interface PortRange {
  readonly start: number;
  readonly end: number;
  /** Marked `*` by netsh: an exclusion an administrator added (persistent), not one drawn at boot. */
  readonly administered: boolean;
}

export interface DynamicRange {
  readonly start: number;
  readonly end: number;
}

/**
 * The test seam: a file whose text stands for `netsh ... show excludedportrange` (a port made to
 * look reserved without changing anything on the machine).
 */
export const EXCLUDED_RANGES_FILE_VARIABLE = 'YANKIPILOT_EXCLUDED_RANGES_FILE';

/**
 * The ranges in `netsh int ipv4 show excludedportrange protocol=tcp`. Read by shape, not by words:
 * the headings are in the system's language (and its OEM code page), a range is a line of two
 * numbers, an administered one ends in `*`.
 */
export function parseExcludedRanges(text: string): PortRange[] {
  const ranges: PortRange[] = [];
  for (const line of text.split(/\r?\n/)) {
    const match = /^\s*(\d{1,5})\s+(\d{1,5})\s*(\*)?\s*$/.exec(line);
    if (match?.[1] === undefined || match[2] === undefined) continue;
    const start = Number(match[1]);
    const end = Number(match[2]);
    if (start < 1 || end > 65535 || end < start) continue;
    ranges.push({ start, end, administered: match[3] !== undefined });
  }
  return ranges;
}

/**
 * The range in `netsh int ipv4 show dynamicport tcp`: two lines `<words> : <number>`, the start
 * port first and the number of ports second, in every language.
 */
export function parseDynamicRange(text: string): DynamicRange {
  const numbers: number[] = [];
  for (const line of text.split(/\r?\n/)) {
    const match = /:\s*(\d+)\s*$/.exec(line);
    if (match?.[1] !== undefined) numbers.push(Number(match[1]));
  }
  const [start, count] = numbers;
  if (start === undefined || count === undefined || start < 1 || count < 1 || start + count > 65536)
    throw new Error(
      `could not read the dynamic port range from netsh: ${text.trim().slice(0, 200)}`,
    );
  return { start, end: start + count - 1 };
}

async function netsh(args: readonly string[]): Promise<string> {
  const result = await run('netsh', args, { timeoutMs: 60_000 });
  if (result.code !== 0)
    throw new Error(`netsh ${args.join(' ')} exited with ${String(result.code)}`);
  return result.output;
}

/** The TCP ranges Windows excludes from binding now (read-only; no elevation needed). */
export async function readExcludedRanges(): Promise<PortRange[]> {
  const file = process.env[EXCLUDED_RANGES_FILE_VARIABLE];
  if (file !== undefined && file !== '') return parseExcludedRanges(readFileSync(file, 'utf8'));
  return parseExcludedRanges(
    await netsh(['int', 'ipv4', 'show', 'excludedportrange', 'protocol=tcp']),
  );
}

/** Windows' dynamic TCP range (read-only). */
export async function readDynamicRange(): Promise<DynamicRange> {
  return parseDynamicRange(await netsh(['int', 'ipv4', 'show', 'dynamicport', 'tcp']));
}

export function rangeHolding(port: number, ranges: readonly PortRange[]): PortRange | undefined {
  return ranges.find((range) => range.start <= port && port <= range.end);
}

/** The one plain sentence a refused start says. */
export function reservedSentence(what: string, port: number, range: PortRange): string {
  const span = `${String(range.start)}-${String(range.end)}`;
  return range.administered
    ? `The ${what} port ${String(port)} lies inside ${span}, a range an administrator excluded on this machine (netsh marks it *), so nothing may listen there; nothing was started, and \`report --day <day>\` still reads the day rows.`
    : `The ${what} port ${String(port)} lies inside ${span}, a range Windows reserved for its own use when this machine last started, so nothing may listen there until the reservation moves (it may at the next restart of the machine); nothing was started, and \`report --day <day>\` still reads the day rows.`;
}

/**
 * Refuses (throws the sentence) when the pilot's node port is excluded now. The check is an early
 * warning only: when the ranges cannot be read (policy, a timeout under load) it says so in one
 * line and the command goes on. The supervisor's control and seat ports are not checked: they are
 * not kept, each supervisor start asks Windows for a free one (`listen(0)`), and Windows never
 * hands out an excluded port.
 */
export async function refuseReservedNodePort(
  port: number,
  say: (line: string) => void = console.log,
  read: () => Promise<PortRange[]> = readExcludedRanges,
): Promise<void> {
  let ranges: PortRange[];
  try {
    ranges = await read();
  } catch (error) {
    say(
      `could not read Windows' excluded port ranges (${error instanceof Error ? error.message : String(error)}); the node port is not checked`,
    );
    return;
  }
  const range = rangeHolding(port, ranges);
  if (range !== undefined) throw new Error(reservedSentence("pilot's node", port, range));
}

/**
 * Where a kept port is chosen: below Windows' dynamic range (nothing hands those out, and the
 * ranges drawn at boot sit inside the dynamic range), above the ports services usually take.
 * When a machine's dynamic range starts too low to leave room, the space above it.
 */
export function choiceSpace(dynamic: DynamicRange): { start: number; end: number } {
  const LOW = 20000;
  if (dynamic.start - 1 - LOW >= 1000) return { start: LOW, end: dynamic.start - 1 };
  if (65535 - dynamic.end >= 1000) return { start: dynamic.end + 1, end: 65535 };
  throw new Error(
    `Windows' dynamic port range ${String(dynamic.start)}-${String(dynamic.end)} leaves no room for a kept port`,
  );
}

/** Whether a listener can bind 127.0.0.1:`port` now. */
export function canBind(port: number): Promise<boolean> {
  return new Promise((resolve) => {
    const server = createServer();
    server.once('error', () => {
      resolve(false);
    });
    server.listen(port, '127.0.0.1', () => {
      server.close(() => {
        resolve(true);
      });
    });
  });
}

export interface PortChoice {
  readonly port: number;
  readonly why: string;
}

/** A port in `choiceSpace` outside every excluded range that binds now (pure but for the probes). */
export async function choosePortFrom(
  dynamic: DynamicRange,
  excluded: readonly PortRange[],
  probe: (port: number) => Promise<boolean> = canBind,
  random: () => number = Math.random,
): Promise<PortChoice> {
  const space = choiceSpace(dynamic);
  for (let attempt = 0; attempt < 200; attempt += 1) {
    const port = space.start + Math.floor(random() * (space.end - space.start + 1));
    if (rangeHolding(port, excluded) !== undefined) continue;
    if (!(await probe(port))) continue;
    return {
      port,
      why: `in ${String(space.start)}-${String(space.end)}: outside Windows' dynamic range ${String(dynamic.start)}-${String(dynamic.end)} (which it hands out and where it draws its reservations at every boot) and outside the ${String(excluded.length)} excluded ranges it lists now`,
    };
  }
  throw new Error(`no free port in ${String(space.start)}-${String(space.end)} after 200 tries`);
}

/** Chooses a port to keep (the node's), reading Windows' ranges first. */
export async function choosePort(): Promise<PortChoice> {
  return choosePortFrom(await readDynamicRange(), await readExcludedRanges());
}
