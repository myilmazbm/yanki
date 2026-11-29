import type { ValueSpan } from '../storage/Storage.js';

/**
 * The contiguous watermark of one counter (`seq` or `rev`) of one conversation
 * (docs/protocol.md "İstemcinin imleçleri: bitişik su işareti").
 *
 * `watermark` is the highest value up to which everything is applied; `applied` holds what was
 * applied above it, as sorted, disjoint, non-adjacent spans whose first one starts above
 * `watermark + 1`. A value applied out of order never moves the watermark past a hole; when a
 * hole closes the watermark advances to the highest value that is contiguous again.
 *
 * Pure functions over immutable values: every operation returns a new cursor.
 */
export interface Cursor {
  readonly watermark: bigint;
  readonly applied: readonly ValueSpan[];
}

function normalize(watermark: bigint, spans: readonly ValueSpan[]): Cursor {
  const sorted = spans
    .filter((span) => span.to > watermark && span.from <= span.to)
    .map((span) => ({ from: span.from > watermark ? span.from : watermark + 1n, to: span.to }))
    .sort((a, b) => (a.from < b.from ? -1 : a.from > b.from ? 1 : 0));
  const merged: ValueSpan[] = [];
  for (const span of sorted) {
    const last = merged.at(-1);
    if (last !== undefined && span.from <= last.to + 1n) {
      if (span.to > last.to) last.to = span.to;
    } else {
      merged.push({ from: span.from, to: span.to });
    }
  }
  let next = watermark;
  while (merged.length > 0 && (merged[0]?.from ?? 0n) <= next + 1n) {
    const first = merged.shift();
    if (first !== undefined && first.to > next) next = first.to;
  }
  return { watermark: next, applied: merged };
}

/** A cursor at `watermark` with nothing applied above it. */
export function cursorAt(watermark: bigint): Cursor {
  return { watermark, applied: [] };
}

/** The cursor stored on a conversation row. */
export function cursorOf(watermark: bigint, applied: readonly ValueSpan[]): Cursor {
  return normalize(watermark, applied);
}

/** Record one applied value (an event). A value at or below the watermark changes nothing. */
export function applyValue(cursor: Cursor, value: bigint): Cursor {
  if (value <= cursor.watermark) return cursor;
  return normalize(cursor.watermark, [...cursor.applied, { from: value, to: value }]);
}

/**
 * Record an authoritative read of `[from, to]`: every value in it is applied, the ones the read
 * did not return included (invisible or overwritten, rule 2). An empty range changes nothing.
 */
export function applyRange(cursor: Cursor, from: bigint, to: bigint): Cursor {
  if (from > to || to <= cursor.watermark) return cursor;
  return normalize(cursor.watermark, [...cursor.applied, { from, to }]);
}

/**
 * Raise the watermark to at least `value` unconditionally: the history frontier moved
 * (rule 3, rule 4's skip) or a replay proved everything up to `value` (`ReplayComplete`).
 */
export function raiseTo(cursor: Cursor, value: bigint): Cursor {
  if (value <= cursor.watermark) return cursor;
  return normalize(value, cursor.applied);
}

/** The highest value applied, contiguous or not. */
export function highestApplied(cursor: Cursor): bigint {
  return cursor.applied.at(-1)?.to ?? cursor.watermark;
}

/** The values missing between the watermark and `target` (inclusive), as spans. */
export function holesUpTo(cursor: Cursor, target: bigint): ValueSpan[] {
  const holes: ValueSpan[] = [];
  let next = cursor.watermark + 1n;
  for (const span of cursor.applied) {
    if (next > target) break;
    if (span.from > next)
      holes.push({ from: next, to: span.from - 1n < target ? span.from - 1n : target });
    next = span.to + 1n;
  }
  if (next <= target) holes.push({ from: next, to: target });
  return holes;
}
