/**
 * The meeting's tile layout (T9): the grid view, which shows at most `maxTiles` tiles at a time
 * and pages the rest, and the speaker view (one large tile, a strip of small ones, paged). It
 * reports which keys are on screen, because the caller subscribes only to those (T9, T17).
 *
 * Presentation and layout only: the caller gives the keys (participants, or a screen share), the
 * tile for each key (`VideoTile`) and the limit; the grid keeps only the page shown and the size
 * of its box. It measures its box (ResizeObserver): when the box cannot hold `maxTiles` tiles at a
 * readable width, a page holds fewer, so the visible set can change on a resize too, and the
 * report follows it. It is reported after every change of the set, never twice for the same set,
 * and not before the box was first measured: the first report is already the set that fits (an
 * unmeasured grid would report up to `maxTiles` keys the caller would subscribe to and drop again).
 */
import { ChevronLeft, ChevronRight } from 'lucide-react';
import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import type { ComponentPropsWithRef, ReactNode } from 'react';
import { announce, cx, Tooltip, useT } from '../index.ts';
import './call.css';
import { callMessages } from './messages.ts';
import { fitTiles, pageOf, TILE_RATIO, tilesInRow, tilesThatFit } from './tileLayout.ts';
import type { Area } from './tileLayout.ts';

/**
 * The narrowest a tile gets before a page holds fewer tiles, in rem (so it follows the person's
 * font size): enough for a face and a name; the strip's small tiles have this width. It decides
 * how many videos a page holds (T9). A literal size, reviewed and accepted as an exception to the
 * kit's tokens-only rule (the lead, 2026-12-14): it is a rule of the grid, not a size of the theme,
 * it moves with the memory measurement of a meeting, and a token would put call-only bytes into
 * the first load's stylesheet.
 */
const MIN_TILE_REM = 10;

/** Where a tile is drawn: in the grid, as the speaker view's large tile, or in its strip. */
export type TilePlace = 'grid' | 'main' | 'strip';

export interface TileGridProps {
  /** One key per tile, in the order to show them (participants, screen shares). */
  readonly keys: readonly string[];
  /** Most tiles on screen at once (the plan starts at 16 and may go down to 9). */
  readonly maxTiles: number;
  readonly layout?: 'grid' | 'speaker';
  /** The speaker view's large tile (a screen share, the active speaker); the first key if absent. */
  readonly speaker?: string;
  readonly renderTile: (key: string, place: TilePlace) => ReactNode;
  /** The keys on screen, in order, each time that set changes. */
  readonly onVisibleChange: (keys: readonly string[]) => void;
  readonly className?: string;
}

interface Measure {
  /** False until the box was read once (the first layout effect). */
  readonly measured: boolean;
  readonly area: Area;
  readonly gap: number;
  readonly minWidth: number;
}

const UNMEASURED: Measure = {
  measured: false,
  area: { width: 0, height: 0 },
  gap: 0,
  minWidth: 0,
};

function sameMeasure(a: Measure, b: Measure): boolean {
  return (
    a.measured === b.measured &&
    a.area.width === b.area.width &&
    a.area.height === b.area.height &&
    a.gap === b.gap &&
    a.minWidth === b.minWidth
  );
}

export function TileGrid({
  keys,
  maxTiles,
  layout = 'grid',
  speaker,
  renderTile,
  onVisibleChange,
  className,
}: TileGridProps) {
  const t = useT(callMessages);
  const box = useRef<HTMLUListElement>(null);
  const [measure, setMeasure] = useState<Measure>(UNMEASURED);
  // The page asked for, per layout: switching layouts starts at the first page.
  const [paging, setPaging] = useState({ layout, page: 0 });
  const requested = paging.layout === layout ? paging.page : 0;

  useLayoutEffect(() => {
    const element = box.current;
    if (element === null) return;
    const read = (): void => {
      const rootFont = Number.parseFloat(getComputedStyle(document.documentElement).fontSize);
      const next: Measure = {
        measured: true,
        area: { width: element.clientWidth, height: element.clientHeight },
        gap: Number.parseFloat(getComputedStyle(element).rowGap) || 0,
        minWidth: (Number.isFinite(rootFont) ? rootFont : 0) * MIN_TILE_REM,
      };
      setMeasure((current) => (sameMeasure(current, next) ? current : next));
    };
    read();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(read);
    observer.observe(element);
    return () => {
      observer.disconnect();
    };
  }, []);

  const { measured, area, gap, minWidth } = measure;
  const max = Math.max(1, Math.floor(maxTiles));
  let visible: readonly string[];
  let page: number;
  let pages: number;
  let main: string | undefined;
  let tileWidth = 0;
  let mainWidth = 0;
  let stripWidth = 0;

  if (layout === 'speaker' && keys.length > 0) {
    main = speaker !== undefined && keys.includes(speaker) ? speaker : keys.at(0);
    const others = keys.filter((key) => key !== main);
    stripWidth = minWidth;
    const perStrip = Math.min(Math.max(1, max - 1), tilesInRow(area.width, gap, stripWidth));
    const strip = pageOf(others, perStrip, requested);
    visible = main === undefined ? strip.keys : [main, ...strip.keys];
    page = strip.page;
    pages = strip.pages;
    const stripHeight = others.length === 0 ? 0 : stripWidth / TILE_RATIO + gap;
    mainWidth = fitTiles(1, { width: area.width, height: area.height - stripHeight }, gap).width;
  } else {
    const perPage = tilesThatFit(max, area, gap, minWidth);
    const grid = pageOf(keys, perPage, requested);
    visible = grid.keys;
    page = grid.page;
    pages = grid.pages;
    tileWidth = fitTiles(visible.length, area, gap).width;
  }

  // Report the visible set when it changes, once the box was measured (the layout effect's state
  // update renders again before paint, but React runs this effect of the first render before
  // that); `\u0000` cannot occur in a key of ours.
  const visibleId = visible.join('\u0000');
  const reported = useRef<string | null>(null);
  useEffect(() => {
    if (!measured || reported.current === visibleId) return;
    reported.current = visibleId;
    onVisibleChange(visible);
  }, [measured, visible, visibleId, onVisibleChange]);

  const turn = (to: number): void => {
    if (to < 0 || to >= pages || to === page) return;
    setPaging({ layout, page: to });
    announce(t('pageOf', { page: to + 1, pages }));
  };

  // The pager goes away when one page is left (people left, the window grew). With the focus on
  // one of its buttons that would drop it to the page's body: it moves to the grid's region
  // instead (read as "Participants"), where Tab reaches the call bar again. React ignores the
  // blur the removal causes, so the flag is still set when the effect runs.
  const paged = pages > 1;
  const region = useRef<HTMLElement>(null);
  const focusInPager = useRef(false);
  useLayoutEffect(() => {
    if (paged || !focusInPager.current) return;
    focusInPager.current = false;
    region.current?.focus();
  }, [paged]);

  const width = (value: number) => (value > 0 ? { width: value } : undefined);

  return (
    <section
      ref={region}
      tabIndex={-1}
      aria-label={t('participants')}
      className={cx('yc:flex yc:min-h-0 yc:flex-col yc:gap-2', className)}
    >
      <ul
        ref={box}
        className={cx(
          'yc:flex yc:min-h-0 yc:flex-1 yc:gap-2',
          layout === 'speaker'
            ? 'yc:flex-col yc:items-center'
            : 'yc:flex-wrap yc:content-center yc:justify-center',
        )}
      >
        {layout === 'speaker' && main !== undefined ? (
          <>
            <li className="yc:flex yc:min-h-0 yc:w-full yc:flex-1 yc:items-center yc:justify-center">
              <div className="yc:aspect-video yc:max-h-full yc:w-full" style={width(mainWidth)}>
                {renderTile(main, 'main')}
              </div>
            </li>
            {visible.length > 1 ? (
              <li className="yc:flex yc:w-full yc:justify-center">
                <ul className="yc:flex yc:gap-2">
                  {visible.slice(1).map((key) => (
                    <li key={key} className="yc:shrink-0" style={width(stripWidth)}>
                      {renderTile(key, 'strip')}
                    </li>
                  ))}
                </ul>
              </li>
            ) : null}
          </>
        ) : (
          visible.map((key) => (
            <li
              key={key}
              className={tileWidth > 0 ? 'yc:shrink-0' : 'yc:w-full'}
              style={width(tileWidth)}
            >
              {renderTile(key, 'grid')}
            </li>
          ))
        )}
      </ul>
      {paged ? (
        <div
          onFocus={() => {
            focusInPager.current = true;
          }}
          onBlur={() => {
            focusInPager.current = false;
          }}
          className="yc:flex yc:items-center yc:justify-center yc:gap-2 yc:text-sm yc:text-fg"
        >
          <PageButton
            label={t('previousPage')}
            icon={<ChevronLeft aria-hidden />}
            atEnd={page === 0}
            onClick={() => {
              turn(page - 1);
            }}
          />
          <span className="yc:tabular-nums">{t('pageOf', { page: page + 1, pages })}</span>
          <PageButton
            label={t('nextPage')}
            icon={<ChevronRight aria-hidden />}
            atEnd={page === pages - 1}
            onClick={() => {
              turn(page + 1);
            }}
          />
        </div>
      ) : null}
    </section>
  );
}

/**
 * Previous or next page. At the end it is `aria-disabled`, not `disabled`: a button that becomes
 * disabled under the focus would drop it (pressing Next onto the last page).
 */
function PageButton({
  label,
  icon,
  atEnd,
  onClick,
}: {
  readonly label: string;
  readonly icon: ReactNode;
  readonly atEnd: boolean;
  readonly onClick: () => void;
}) {
  return (
    <Tooltip content={label}>
      <PageButtonTarget
        aria-label={label}
        aria-disabled={atEnd || undefined}
        onClick={onClick}
        className="yc:inline-flex yc:size-(--yk-size-control-md) yc:items-center yc:justify-center yc:rounded-md yc:border yc:border-line-strong yc:bg-surface yc:text-fg yc:hover:bg-hover yc:aria-disabled:cursor-not-allowed yc:aria-disabled:border-dashed yc:aria-disabled:opacity-60 yc:[&_svg]:size-(--yk-size-icon-md)"
      >
        {icon}
      </PageButtonTarget>
    </Tooltip>
  );
}

/** The button under the tooltip; the tooltip repeats its name, so it is not its description. */
function PageButtonTarget(props: ComponentPropsWithRef<'button'>) {
  return <button {...props} type="button" aria-describedby={undefined} />;
}
