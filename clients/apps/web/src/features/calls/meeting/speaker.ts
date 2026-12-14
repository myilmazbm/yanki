// Who the speaker view shows large (docs/m5-plan.md T9): pure, so the view and its test share it.
//
// The rule, so that the view does not jump at every cough:
// 1. A tile the person pinned is the large one, whatever else happens.
// 2. Else a shared screen is (one at a time: `firstShare`).
// 3. Else the active speaker: another person takes the large tile only after speaking without a
//    pause for `TAKE_AFTER_MS`, only while the one shown is silent, and never sooner than
//    `STAY_AT_LEAST_MS` after the previous change. This device's own person is never the large
//    tile (one does not need to see oneself speak). With nobody chosen yet, the first other person
//    is shown.

/** How long someone speaks without a pause before the large tile turns to them. */
export const TAKE_AFTER_MS = 1_500;
/** The large tile stays at least this long once it turned. */
export const STAY_AT_LEAST_MS = 4_000;

export interface SpeakerState {
  /** The person shown large (`undefined`: nobody yet). */
  readonly main?: string;
  /** When the large tile last turned. */
  readonly since: number;
  /** Since when each person speaks without a pause. */
  readonly speakingSince: ReadonlyMap<string, number>;
}

export const NO_SPEAKER: SpeakerState = { since: -Infinity, speakingSince: new Map() };

/**
 * The next state from the people present (in the room's order, this device's own person excluded)
 * and those speaking now, at `now` (a monotonic clock).
 */
export function followSpeaker(
  state: SpeakerState,
  present: readonly string[],
  speaking: ReadonlySet<string>,
  now: number,
): SpeakerState {
  const speakingSince = new Map<string, number>();
  for (const id of present)
    if (speaking.has(id)) speakingSince.set(id, state.speakingSince.get(id) ?? now);
  let { main, since } = state;
  if (main === undefined || !present.includes(main)) {
    // The one shown left (or nobody was shown): the longest speaker, else the first person.
    let longest: string | undefined;
    let longestSince = Infinity;
    for (const [id, from] of speakingSince)
      if (from < longestSince) {
        longest = id;
        longestSince = from;
      }
    const next = longest ?? present.at(0);
    if (next !== main) {
      main = next;
      since = now;
    }
  } else if (!speaking.has(main) && now - since >= STAY_AT_LEAST_MS) {
    let best: string | undefined;
    let bestSince = Infinity;
    for (const [id, from] of speakingSince)
      if (now - from >= TAKE_AFTER_MS && from < bestSince) {
        best = id;
        bestSince = from;
      }
    if (best !== undefined) {
      main = best;
      since = now;
    }
  }
  return main === undefined ? { since, speakingSince } : { main, since, speakingSince };
}

/**
 * The one screen shown when two people started sharing at once (one at a time, docs/m5-plan.md
 * is silent on more): the lowest identity, the same choice on every device; the other device stops
 * its own share.
 */
export function firstShare(sharing: readonly string[]): string | undefined {
  return [...sharing].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0)).at(0);
}
