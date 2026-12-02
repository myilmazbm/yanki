import type { StateSnapshot } from 'react-virtuoso';

/**
 * Where a list opens: the row at `index` (an index into the list's data) at the top of the screen
 * (`start`: the first unread message), in its middle (`center`: a jump's target) or at the bottom
 * (`end`: the newest message).
 */
export interface Anchor {
  readonly index: number;
  readonly align: 'start' | 'center' | 'end';
}

/** The list's content around the rows: the header above them, the footer below. */
export interface Frame {
  readonly header: number;
  readonly footer: number;
  /** The height of the list's scrolling box. */
  readonly height: number;
}

/**
 * The scroll position at which the list shows `anchor` (m3-web-open), with `sizeAt(i)` the height
 * of row `i` of `count`: the virtual list's own arithmetic (react-virtuoso's `scrollToIndex`
 * without offsets or sticky parts), clamped to what the content allows.
 */
export function anchoredTop(
  sizeAt: (index: number) => number,
  count: number,
  anchor: Anchor,
  frame: Frame,
): number {
  let above = 0;
  let total = 0;
  for (let index = 0; index < count; index += 1) {
    const size = sizeAt(index);
    if (index < anchor.index) above += size;
    total += size;
  }
  const max = Math.max(0, frame.header + total + frame.footer - frame.height);
  const at = frame.header + above;
  const top =
    anchor.align === 'end'
      ? max
      : anchor.align === 'start'
        ? at
        : at + sizeAt(anchor.index) / 2 - frame.height / 2;
  return Math.min(max, Math.max(0, Math.round(top)));
}

/** Rows `from`..`to` (inclusive) measured once off screen; `sizes[i]` is row `from + i`. */
export interface Measured {
  readonly from: number;
  readonly to: number;
  readonly sizes: readonly number[];
}

/**
 * What else must be measured before the list can be placed at `anchor` with every row on screen
 * at its measured size: `undefined` when nothing, else the wider stretch to draw off screen (the
 * missing side doubled). Rows not measured count `fallback` (the list's estimate); the rows on
 * screen are found with that estimate, and a wider stretch moves them, so the caller asks again.
 */
export function stillToMeasure(
  measured: Measured,
  count: number,
  anchor: Anchor,
  frame: Frame,
  fallback: number,
): { readonly from: number; readonly to: number } | undefined {
  const sizeAt = (index: number): number =>
    index >= measured.from && index <= measured.to
      ? (measured.sizes[index - measured.from] ?? fallback)
      : fallback;
  const top = anchoredTop(sizeAt, count, anchor, frame);
  const bottom = top + frame.height;
  let offset = frame.header;
  let first = -1;
  let last = -1;
  for (let index = 0; index < count && offset < bottom; index += 1) {
    const end = offset + sizeAt(index);
    if (end > top) {
      if (first < 0) first = index;
      last = index;
    }
    offset = end;
  }
  if (first < 0 || (first >= measured.from && last <= measured.to)) return undefined;
  const width = measured.to - measured.from + 1;
  return {
    from:
      first < measured.from ? Math.max(0, Math.min(first, measured.from - width)) : measured.from,
    to: last > measured.to ? Math.min(count - 1, Math.max(last, measured.to + width)) : measured.to,
  };
}

/** The first stretch to measure for `anchor`: about a screen of short rows on the side that shows. */
export function firstStretch(
  count: number,
  anchor: Anchor,
  rows: number,
): { readonly from: number; readonly to: number } {
  const last = count - 1;
  if (anchor.align === 'end') return { from: Math.max(0, last - rows + 1), to: last };
  if (anchor.align === 'start')
    return { from: anchor.index, to: Math.min(last, anchor.index + rows - 1) };
  const half = Math.ceil(rows / 2);
  return { from: Math.max(0, anchor.index - half), to: Math.min(last, anchor.index + half) };
}

/**
 * The list's size ranges for `count` rows: the measured ones at their size, every other row at
 * `fallback` (the size the list gives a row it has not measured), so the list mounted from them
 * lays out exactly as {@link anchoredTop} counted.
 */
export function rangesOf(
  measured: Measured,
  count: number,
  fallback: number,
): StateSnapshot['ranges'] {
  const ranges: { startIndex: number; endIndex: number; size: number }[] = [];
  const push = (index: number, size: number): void => {
    const previous = ranges.at(-1);
    if (previous?.size === size && previous.endIndex === index - 1) previous.endIndex = index;
    else ranges.push({ startIndex: index, endIndex: index, size });
  };
  if (measured.from > 0)
    ranges.push({ startIndex: 0, endIndex: measured.from - 1, size: fallback });
  for (const [offset, size] of measured.sizes.entries()) push(measured.from + offset, size);
  if (measured.to < count - 1)
    ranges.push({ startIndex: measured.to + 1, endIndex: count - 1, size: fallback });
  return ranges;
}
