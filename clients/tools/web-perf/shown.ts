// The rule by which the measure counts a row (m3-web-open, P20 (gz) 1: the measure is what the
// user sees). `measure.mjs` hands this function's source to the page with `probe.js`, so it must
// not use anything outside itself; the page passes the browser's own `view`, the test a stand-in.

/** A box as `getBoundingClientRect()` gives it. */
export interface Box {
  readonly top: number;
  readonly bottom: number;
  readonly left: number;
  readonly right: number;
}

/** What of an element the rule reads. */
export interface ElementLike {
  readonly parentElement: ElementLike | null;
  getBoundingClientRect(): Box;
  contains(other: ElementLike | null): boolean;
}

/** The computed style properties the rule reads. */
export interface StyleLike {
  readonly display: string;
  readonly visibility: string;
  readonly opacity: string;
  readonly overflowX: string;
  readonly overflowY: string;
}

/** The page: its computed styles, its hit test and its viewport. */
export interface View {
  style(element: ElementLike): StyleLike;
  /** `document.elementFromPoint`: the topmost element at a viewport point that takes hits. */
  hit(x: number, y: number): ElementLike | null;
  readonly width: number;
  readonly height: number;
}

/**
 * Whether the user could see `row` now: it has a box, a part of that box lies inside the viewport
 * and inside every ancestor that clips its content (the list's scroller among them), neither it
 * nor an ancestor is `display: none` or fully transparent, it is not `visibility: hidden` (the
 * row's own computed value: visibility is inherited, and a hidden ancestor hides it unless the row
 * itself is made visible again), and nothing lies over it: a hit test at three points across the
 * middle of its visible part reaches the row or one of its children at one point at least (an
 * overlay with `pointer-events: none` is not seen by a hit test and is not caught).
 */
export function rowShown(row: ElementLike, view: View): boolean {
  const own = view.style(row);
  if (own.visibility !== 'visible') return false;
  const box = row.getBoundingClientRect();
  let top = Math.max(box.top, 0);
  let bottom = Math.min(box.bottom, view.height);
  let left = Math.max(box.left, 0);
  let right = Math.min(box.right, view.width);
  for (let element: ElementLike | null = row; element !== null; element = element.parentElement) {
    const style = element === row ? own : view.style(element);
    if (style.display === 'none' || Number(style.opacity) === 0) return false;
    if (element === row) continue;
    const clipsY = style.overflowY !== 'visible';
    const clipsX = style.overflowX !== 'visible';
    if (!clipsX && !clipsY) continue;
    const clip = element.getBoundingClientRect();
    if (clipsY) {
      top = Math.max(top, clip.top);
      bottom = Math.min(bottom, clip.bottom);
    }
    if (clipsX) {
      left = Math.max(left, clip.left);
      right = Math.min(right, clip.right);
    }
  }
  if (bottom - top < 1 || right - left < 1) return false;
  const y = (top + bottom) / 2;
  for (const part of [0.5, 0.25, 0.75]) {
    const hit = view.hit(left + (right - left) * part, y);
    if (hit !== null && row.contains(hit)) return true;
  }
  return false;
}
