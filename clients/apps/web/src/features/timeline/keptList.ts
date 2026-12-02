import type { StateSnapshot } from 'react-virtuoso';
import type { TimelineEntry } from '../../data/index.ts';
import type { Anchor } from './measuredOpen.ts';

/**
 * What a row's height depends on besides its entry: the list draws the same entry taller or
 * shorter when one of these differs (the unread divider, the jump target's mark, the M3 parts, a
 * queued send while offline, a failure note).
 */
export interface RowInputs {
  readonly firstUnreadKey: string | undefined;
  readonly highlight: string | undefined;
  readonly m3: boolean;
  readonly offline: boolean;
  readonly failures: unknown;
}

/**
 * The timeline list as it was when its conversation was left (m3-web-switch3): the sizes the
 * virtual list measured and what they were measured under. Kept in the window's
 * `Timeline.listState` (the hooks keep the window for a revisit and drop it, with this, when its
 * conversation changes), taken once by the next list of that window and used only while
 * everything it measured is still true; otherwise the list measures again (the first open's path).
 */
export class KeptList {
  constructor(
    /** The window's rows when the sizes were taken (the list's data, index for index). */
    readonly entries: readonly TimelineEntry[],
    readonly ranges: StateSnapshot['ranges'],
    readonly inputs: RowInputs,
    /** The page's look ({@link pageLook}) when the conversation was left. */
    readonly look: string,
    /** The list's box ({@link boxOf}) when its rows were last laid out. */
    readonly box: string,
  ) {}
}

/**
 * The page-wide settings a row's height depends on and that change without the list's own box
 * changing size: the document's attributes (theme, language, any density or text setting the app
 * puts there) and the zoom. Read without a layout.
 */
export function pageLook(): string {
  const root = document.documentElement;
  let look = String(window.devicePixelRatio);
  for (const attribute of root.attributes) look += `|${attribute.name}=${attribute.value}`;
  return look;
}

/**
 * The list's box: its width and its text size (what wraps the rows). The width with its scroll
 * bar (`offsetWidth`, or the observed border box): a list mounting from kept sizes has no scroll
 * bar yet (no height), and gets it back with them.
 */
export function boxOf(scroller: HTMLElement, width: number = scroller.offsetWidth): string {
  return `${String(Math.round(width))}|${getComputedStyle(scroller).fontSize}`;
}

/**
 * What a list mounts from: on a revisit the kept sizes, on a first open the sizes just measured off
 * screen (m3-web-open); for its placement `epoch`, if its box is `box`, placed at `anchor`.
 */
export interface Restore {
  readonly epoch: number;
  readonly state: StateSnapshot;
  readonly box: string;
  readonly anchor: Anchor;
}

function sameInputs(a: RowInputs, b: RowInputs): boolean {
  return (
    a.firstUnreadKey === b.firstUnreadKey &&
    a.highlight === b.highlight &&
    a.m3 === b.m3 &&
    a.offline === b.offline &&
    a.failures === b.failures
  );
}

/**
 * The state the list can be mounted from (`restoreStateFrom`) for `entries`, or `undefined` when
 * `kept` does not describe them: the rows must be the kept rows or their newest part (a reopened
 * window shows its newest page), the same objects (an entry keeps its identity while what it shows
 * is unchanged), drawn under the same inputs and the same page look. The box (width, text size) is
 * checked once the list is laid out ({@link boxOf}).
 *
 * The scroll position is not restored here (`scrollTop: 0`): a non-zero one makes the list wait
 * four frames before it draws a row. The caller places the list at its end before the first paint.
 * When the rows are the newest part of the kept ones, the first row's size is not taken: its
 * grouping (a sender header, a day line) may differ without a row above it.
 */
export function restoredState(
  kept: unknown,
  entries: readonly TimelineEntry[],
  inputs: RowInputs,
  epoch: number,
): Restore | undefined {
  if (!(kept instanceof KeptList) || typeof ResizeObserver === 'undefined') return undefined;
  const shift = kept.entries.length - entries.length;
  if (entries.length === 0 || shift < 0) return undefined;
  for (const [index, entry] of entries.entries())
    if (kept.entries[index + shift] !== entry) return undefined;
  if (!sameInputs(kept.inputs, inputs) || kept.look !== pageLook()) return undefined;
  const from = shift > 0 ? 1 : 0;
  const ranges: StateSnapshot['ranges'] = [];
  for (const range of kept.ranges) {
    const startIndex = Math.max(range.startIndex - shift, from);
    const endIndex = range.endIndex - shift;
    if (endIndex >= startIndex) ranges.push({ startIndex, endIndex, size: range.size });
  }
  return {
    epoch,
    state: { ranges, scrollTop: 0 },
    box: kept.box,
    anchor: { index: entries.length - 1, align: 'end' },
  };
}

/** The kept size of the row at `position` (an index into the list's data), else `fallback`. */
export function keptSize(state: StateSnapshot, position: number, fallback: number): number {
  for (const range of state.ranges)
    if (position >= range.startIndex && position <= range.endIndex) return range.size;
  return fallback;
}
