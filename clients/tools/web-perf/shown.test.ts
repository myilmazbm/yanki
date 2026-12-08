import { describe, expect, it } from 'vitest';
import { rowShown } from './shown.ts';
import type { Box, ElementLike, StyleLike, View } from './shown.ts';

/** A stand-in element: a box, a style and a parent; `contains` follows the parents. */
class Node implements ElementLike {
  style: StyleLike;
  constructor(
    readonly parentElement: Node | null,
    public box: Box,
    style: Partial<StyleLike> = {},
  ) {
    this.style = {
      display: 'block',
      visibility: 'visible',
      opacity: '1',
      overflowX: 'visible',
      overflowY: 'visible',
      ...style,
    };
  }
  getBoundingClientRect(): Box {
    return this.box;
  }
  contains(other: ElementLike | null): boolean {
    for (let node = other; node !== null; node = node.parentElement) if (node === this) return true;
    return false;
  }
}

const box = (top: number, bottom: number, left = 0, right = 800): Box => ({
  top,
  bottom,
  left,
  right,
});

/** A page: the body, a scroller from 100 to 600 px, a row in it, and what a hit test returns. */
function page(rowBox: Box = box(500, 560)) {
  const body = new Node(null, box(0, 1000));
  const scroller = new Node(body, box(100, 600), { overflowX: 'hidden', overflowY: 'auto' });
  const list = new Node(scroller, box(-2000, 600));
  const row = new Node(list, rowBox);
  const text = new Node(row, rowBox);
  let hit: (x: number, y: number) => ElementLike | null = () => text;
  const view: View = {
    style: (element) => {
      if (!(element instanceof Node))
        throw new Error('the page asked for the style of an element it did not make');
      return element.style;
    },
    hit: (x, y) => hit(x, y),
    width: 1000,
    height: 1000,
  };
  return {
    scroller,
    list,
    row,
    view,
    hitWith: (next: typeof hit) => {
      hit = next;
    },
  };
}

describe('rowShown', () => {
  it('counts a row inside the scroller that a hit test reaches', () => {
    const { row, view } = page();
    expect(rowShown(row, view)).toBe(true);
  });

  it('does not count a row the list keeps hidden (visibility inherited from an ancestor)', () => {
    const { row, view } = page();
    row.style = { ...row.style, visibility: 'hidden' };
    expect(rowShown(row, view)).toBe(false);
  });

  it('does not count a row under a transparent or undisplayed ancestor', () => {
    const transparent = page();
    transparent.list.style = { ...transparent.list.style, opacity: '0' };
    expect(rowShown(transparent.row, transparent.view)).toBe(false);
    const undisplayed = page();
    undisplayed.scroller.style = { ...undisplayed.scroller.style, display: 'none' };
    expect(rowShown(undisplayed.row, undisplayed.view)).toBe(false);
  });

  it('does not count a row outside the scroller box, though inside the viewport', () => {
    const below = page(box(620, 680));
    expect(rowShown(below.row, below.view)).toBe(false);
    const above = page(box(20, 90));
    expect(rowShown(above.row, above.view)).toBe(false);
    // Partly inside: the user sees a part of it.
    const partly = page(box(580, 640));
    expect(rowShown(partly.row, partly.view)).toBe(true);
  });

  it('does not count a row an overlay covers, and counts one an overlay covers only in part', () => {
    const covered = page();
    const overlay = new Node(null, box(0, 1000));
    covered.hitWith(() => overlay);
    expect(rowShown(covered.row, covered.view)).toBe(false);
    const inPart = page();
    inPart.hitWith((x) => (x > 300 && x < 500 ? overlay : inPart.row));
    expect(rowShown(inPart.row, inPart.view)).toBe(true);
  });

  it('does not count a row without a box', () => {
    const { row, view } = page(box(300, 300));
    expect(rowShown(row, view)).toBe(false);
  });
});
