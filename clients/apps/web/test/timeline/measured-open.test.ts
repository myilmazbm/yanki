// Where a placement without kept sizes opens (m3-web-open): the arithmetic the list is placed
// with in its first observation, and when the rows measured off screen cover the screen. jsdom
// has no layout, so the browser's part (the measure, the observation) is the tool's to time.
import { expect, test } from 'vitest';
import {
  anchoredTop,
  firstStretch,
  rangesOf,
  stillToMeasure,
} from '../../src/features/timeline/measuredOpen.ts';

const FRAME = { header: 40, footer: 8, height: 400 };
const sizes = (count: number, size = 50) => Array.from({ length: count }, () => size);

test('newest message: the end; first unread: its row at the top; jump target: in the middle', () => {
  const rows = sizes(30);
  const at = (index: number) => rows[index] ?? 0;
  // 40 + 30 × 50 + 8 − 400
  expect(anchoredTop(at, 30, { index: 29, align: 'end' }, FRAME)).toBe(1148);
  expect(anchoredTop(at, 30, { index: 10, align: 'start' }, FRAME)).toBe(540);
  // 40 + 10 × 50 + 25 − 200
  expect(anchoredTop(at, 30, { index: 10, align: 'center' }, FRAME)).toBe(365);
  // Clamped: a target near either end is shown with the list at that end.
  expect(anchoredTop(at, 30, { index: 1, align: 'center' }, FRAME)).toBe(0);
  expect(anchoredTop(at, 30, { index: 28, align: 'start' }, FRAME)).toBe(1148);
});

test('a conversation shorter than the screen, and one of one message, stand at the top', () => {
  expect(anchoredTop(() => 50, 3, { index: 2, align: 'end' }, FRAME)).toBe(0);
  expect(anchoredTop(() => 50, 1, { index: 0, align: 'end' }, FRAME)).toBe(0);
  const one = { from: 0, to: 0, sizes: [50] };
  expect(stillToMeasure(one, 1, { index: 0, align: 'end' }, FRAME, 28)).toBeUndefined();
});

test('the measure widens until every row on screen has its own size', () => {
  const count = 200;
  const anchor = { index: 199, align: 'end' } as const;
  // Four rows of 50 px do not fill 400 px: the rows above them are on screen (seven at the
  // estimate of 28 px); they are drawn next.
  const wider = stillToMeasure({ from: 196, to: 199, sizes: sizes(4) }, count, anchor, FRAME, 28);
  expect(wider).toEqual({ from: 189, to: 199 });
  expect(
    stillToMeasure({ from: 190, to: 199, sizes: sizes(10) }, count, anchor, FRAME, 28),
  ).toBeUndefined();
  // A jump's target: both sides of it.
  const center = { index: 100, align: 'center' } as const;
  expect(stillToMeasure({ from: 99, to: 101, sizes: sizes(3) }, count, center, FRAME, 28)).toEqual({
    from: 94,
    to: 106,
  });
  expect(
    stillToMeasure({ from: 94, to: 106, sizes: sizes(13) }, count, center, FRAME, 28),
  ).toBeUndefined();
  expect(firstStretch(count, center, 24)).toEqual({ from: 88, to: 112 });
});

test('the list is mounted with the measured sizes and the estimate for every other row', () => {
  expect(rangesOf({ from: 3, to: 5, sizes: [50, 50, 70] }, 8, 28)).toEqual([
    { startIndex: 0, endIndex: 2, size: 28 },
    { startIndex: 3, endIndex: 4, size: 50 },
    { startIndex: 5, endIndex: 5, size: 70 },
    { startIndex: 6, endIndex: 7, size: 28 },
  ]);
});
