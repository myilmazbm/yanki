// Waiting for a text on the screen to settle, apart from the browser so that tests can pin it.
// After a load a channel's heading shows its bare name until the team list arrives, then the
// name with its team (P20 (fz)); an answer that names the page reads it once it stops changing
// (P20 (hc) (4)). The wait is bounded: a text that keeps changing is answered as it last read,
// with the fact that it had not settled.

export interface SettleOptions {
  /** How long the text must stay the same to count as settled. */
  readonly quietMs: number;
  /** The longest the wait may take, reads included only up to the last read started in time. */
  readonly limitMs: number;
  /** The pause between two reads. */
  readonly stepMs: number;
}

export const HEADING_SETTLE: SettleOptions = { quietMs: 1_000, limitMs: 4_000, stepMs: 250 };

/** How the app writes a channel's team after its name ("sevkiyat · Lojistik O5", P20 (fz)). */
const TEAM_SEPARATOR = ' · ';

/**
 * The clause a load's answer adds when a conversation's heading reads without a team. Staying the
 * same for the quiet time does not prove the team list has come: on a loaded server it may answer
 * after the wait, and the bare name holds until then. A direct chat or a group never shows a team,
 * so the clause says what to expect if it is a channel. Empty for other pages and for a name that
 * already carries its team.
 */
export function bareTitleNote(heading: string, address: string): string {
  if (heading === '' || heading.includes(TEAM_SEPARATOR)) return '';
  if (!/^chat\/[^/?#]+/.test(address)) return '';
  return ' (if this is a channel, its title gains its team once the app has the team list: look again in a moment)';
}

export interface Settled {
  /** The text as it last read. */
  readonly text: string;
  /** False when it was still changing when the limit came. */
  readonly settled: boolean;
}

/**
 * Reads `read` until it gives the same text for `quietMs`, or until `limitMs` have passed since
 * the first read. `read` must bound itself (a read that cannot find the text gives '' in time).
 */
export async function settledText(
  read: () => Promise<string>,
  options: SettleOptions = HEADING_SETTLE,
  sleep: (ms: number) => Promise<void> = (ms) =>
    new Promise((resolve) => {
      setTimeout(resolve, ms);
    }),
  now: () => number = () => Date.now(),
): Promise<Settled> {
  const start = now();
  let last = await read();
  let since = now();
  while (now() - since < options.quietMs) {
    if (now() - start >= options.limitMs) return { text: last, settled: false };
    await sleep(options.stepMs);
    const next = await read();
    if (next !== last) {
      last = next;
      since = now();
    }
  }
  return { text: last, settled: true };
}
