/**
 * The grid's arithmetic, without the DOM: how wide 16:9 tiles can be in a box, how many fit at a
 * readable size, and which keys a page shows. Pure, so the grid and its tests share it.
 */

export interface Area {
  readonly width: number;
  readonly height: number;
}

/** Width over height of a tile. */
export const TILE_RATIO = 16 / 9;

/**
 * The widest tile `count` tiles can have in `area` with `gap` between them, and the columns that
 * give it (the rows follow). Zero tiles, or no room, give width 0.
 */
export function fitTiles(
  count: number,
  area: Area,
  gap: number,
): { readonly columns: number; readonly width: number } {
  let best = { columns: 1, width: 0 };
  if (count <= 0 || area.width <= 0 || area.height <= 0) return best;
  for (let columns = 1; columns <= count; columns += 1) {
    const rows = Math.ceil(count / columns);
    const byWidth = (area.width - (columns - 1) * gap) / columns;
    const byHeight = ((area.height - (rows - 1) * gap) / rows) * TILE_RATIO;
    const width = Math.floor(Math.min(byWidth, byHeight));
    if (width > best.width) best = { columns, width };
  }
  return best;
}

/**
 * How many tiles a page shows: at most `max`, fewer when `area` cannot hold that many at least
 * `minWidth` wide, never fewer than one. An unmeasured area (zero) holds `max`.
 */
export function tilesThatFit(max: number, area: Area, gap: number, minWidth: number): number {
  const limit = Math.max(1, Math.floor(max));
  if (area.width <= 0 || area.height <= 0) return limit;
  for (let count = limit; count > 1; count -= 1)
    if (fitTiles(count, area, gap).width >= minWidth) return count;
  return 1;
}

/** How many tiles `tileWidth` wide fit side by side in `width`, at least one. */
export function tilesInRow(width: number, gap: number, tileWidth: number): number {
  if (width <= 0 || tileWidth <= 0) return 1;
  return Math.max(1, Math.floor((width + gap) / (tileWidth + gap)));
}

/** The keys of page `page` (clamped to the last one) when each page holds `perPage`. */
export function pageOf<K>(
  keys: readonly K[],
  perPage: number,
  page: number,
): { readonly keys: readonly K[]; readonly page: number; readonly pages: number } {
  const size = Math.max(1, perPage);
  const pages = Math.max(1, Math.ceil(keys.length / size));
  const current = Math.min(Math.max(0, page), pages - 1);
  return { keys: keys.slice(current * size, (current + 1) * size), page: current, pages };
}
