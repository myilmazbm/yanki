import type { AdminMetricRow } from '@yanki/core';
import { useId, useState } from 'react';
import { useT } from '../../ui/index.ts';
import { useAdminApi } from '../api.ts';
import { adminMessages } from '../messages.ts';
import { AsyncStatus, ScreenHeader, useAdminFormat, useAsync } from '../parts.tsx';

/** `GET /admin/metrics` returns at most this many rows (no cursor, docs/admin-api.md). */
const ROW_LIMIT = 10_000;
/** Reads of one window before the screen stops and says the answer is cut (a week on ten nodes takes 11). */
const MAX_READS = 20;
const WINDOWS = {
  hour: 3_600_000,
  sixHours: 21_600_000,
  day: 86_400_000,
  week: 604_800_000,
} as const;
type WindowName = keyof typeof WINDOWS;
export type Statistic = 'p50' | 'p95' | 'p99' | 'max' | 'sum';

/**
 * The minute series of `metrics_1m` (docs/operations.md 12.1) as simple charts: one series at a
 * time, one chart per node (no colour tells nodes apart), the unit read from the series' name
 * (`_ms`, `_bytes`, otherwise a count; per minute unless the series is a level). A distribution
 * shows the percentile chosen; the other kinds their minute's value (`sum`). A minute without a
 * row of a per-minute series is drawn as 0 (`lineOf`). Each chart's rows are also in a table.
 */
export function MetricsScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const [windowName, setWindowName] = useState<WindowName>('day');
  // The window ends at the minute the screen (or its refresh) asked for.
  const [end, setEnd] = useState(() => Date.now());
  const range = { from: end - WINDOWS[windowName], to: end };
  const names = useAsync(() => api.metricNames(range), `names:${windowName}:${String(end)}`);
  const [name, setName] = useState('');
  const chosen = name !== '' ? name : (names.data?.at(0) ?? '');
  const rows = useAsync(
    () =>
      chosen === ''
        ? Promise.resolve({ rows: [], cut: false })
        : readWindow((from) => api.metrics(chosen, { from, to: range.to }, ROW_LIMIT), range.from),
    `rows:${chosen}:${windowName}:${String(end)}`,
  );
  const windowId = useId();
  const nameId = useId();
  const [statistic, setStatistic] = useState<Statistic>('p99');
  const distribution = (rows.data?.rows ?? []).some(
    (row) => row.p99 !== undefined && row.p99 !== null,
  );
  const shown: Statistic = distribution ? (statistic === 'sum' ? 'p99' : statistic) : 'sum';
  const byNode = new Map<string, AdminMetricRow[]>();
  for (const row of rows.data?.rows ?? []) {
    const list = byNode.get(row.nodeId) ?? [];
    list.push(row);
    byNode.set(row.nodeId, list);
  }

  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('metricsTitle')}
        description={t('metricsHint')}
        onRefresh={() => {
          setEnd(Date.now());
        }}
      />
      <div className="flex flex-wrap gap-4">
        <div className="flex flex-col gap-1">
          <label htmlFor={windowId} className="text-sm font-semibold">
            {t('window')}
          </label>
          <select
            id={windowId}
            value={windowName}
            className="h-(--yk-size-control-md) rounded-md border border-line-strong bg-surface px-2 text-md"
            onChange={(event) => {
              setWindowName(event.currentTarget.value as WindowName);
              setEnd(Date.now());
            }}
          >
            {(Object.keys(WINDOWS) as WindowName[]).map((value) => (
              <option key={value} value={value}>
                {t(`window_${value}`)}
              </option>
            ))}
          </select>
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={nameId} className="text-sm font-semibold">
            {t('series')}
          </label>
          <select
            id={nameId}
            value={chosen}
            disabled={names.data === undefined || names.data.length === 0}
            className="h-(--yk-size-control-md) max-w-md rounded-md border border-line-strong bg-surface px-2 text-md"
            onChange={(event) => {
              setName(event.currentTarget.value);
            }}
          >
            {(names.data ?? []).map((value) => (
              <option key={value} value={value}>
                {value}
              </option>
            ))}
          </select>
        </div>
        {distribution ? (
          <fieldset className="flex flex-col gap-1">
            <legend className="text-sm font-semibold">{t('statistic')}</legend>
            <div className="flex gap-3">
              {(['p50', 'p95', 'p99', 'max'] as const).map((value) => (
                <label key={value} className="flex items-center gap-1 text-md">
                  <input
                    type="radio"
                    name="statistic"
                    value={value}
                    checked={shown === value}
                    onChange={() => {
                      setStatistic(value);
                    }}
                  />
                  {t(`stat_${value}`)}
                </label>
              ))}
            </div>
          </fieldset>
        ) : null}
      </div>
      <AsyncStatus loading={names.loading} error={names.error} onRetry={names.reload} />
      {names.data?.length === 0 ? <p className="text-sm text-fg-muted">{t('noSeries')}</p> : null}
      {chosen === '' ? null : (
        <>
          <AsyncStatus loading={rows.loading} error={rows.error} onRetry={rows.reload} />
          {rows.data?.cut === true ? (
            <p className="text-sm text-fg-muted">{t('metricsTruncated', { max: ROW_LIMIT })}</p>
          ) : null}
          {[...byNode.entries()].map(([nodeId, list]) => (
            <Chart
              key={nodeId}
              name={chosen}
              nodeId={nodeId}
              rows={list}
              statistic={shown}
              range={range}
              cut={rows.data?.cut === true}
            />
          ))}
        </>
      )}
    </section>
  );
}

/**
 * The whole window although one answer holds at most `ROW_LIMIT` rows (docs/admin-api.md "Metriklerde sayfa yok"): rows come
 * bucket first, so a full answer is read on from its last bucket, whose rows the next answer brings again in full.
 */
export async function readWindow(
  read: (from: number) => Promise<AdminMetricRow[]>,
  from: number,
): Promise<{ rows: AdminMetricRow[]; cut: boolean }> {
  const rows: AdminMetricRow[] = [];
  let start = from;
  for (let reads = 0; reads < MAX_READS; reads += 1) {
    const page = await read(start);
    const lastRow = page.at(-1);
    if (page.length < ROW_LIMIT || lastRow === undefined) {
      rows.push(...page);
      return { rows, cut: false };
    }
    const last = Date.parse(lastRow.bucket);
    // One bucket filling a whole answer cannot be read past.
    if (!(last > start)) {
      rows.push(...page);
      return { rows, cut: true };
    }
    rows.push(...page.filter((row) => Date.parse(row.bucket) < last));
    start = last;
  }
  return { rows, cut: true };
}

/** The value a row stands for in the chart. */
function valueOf(row: AdminMetricRow, statistic: Statistic): number | undefined {
  const raw = row[statistic];
  if (raw === null || raw === undefined) return undefined;
  const value = Number(raw);
  return Number.isFinite(value) ? value : undefined;
}

interface Unit {
  readonly of: 'ms' | 'bytes' | 'count';
  /** The value is the minute's total (or increase), not a level read at the minute's end. */
  readonly perMinute: boolean;
}

/**
 * The level and instant-value series of docs/operations.md 12.1 (a closed set): their minute value
 * is what was read at the minute's end, not a count per minute.
 */
const LEVELS: ReadonlySet<string> = new Set([
  'ws.connections',
  'mesh.links',
  'search.index_documents',
  'files.scan_stuck_calls',
  'media.nodes_healthy',
  'media.signal_connections',
  'process.working_set_bytes',
  'threadpool.queue_length',
]);

export function unitOf(name: string, statistic: Statistic): Unit {
  const base = name.split('{', 1).at(0) ?? name;
  const of = base.endsWith('_ms') ? 'ms' : base.endsWith('_bytes') ? 'bytes' : 'count';
  // A distribution's percentile or maximum is one measurement's value.
  return { of, perMinute: statistic === 'sum' && !LEVELS.has(base) };
}

function useUnitText() {
  const t = useT(adminMessages);
  const f = useAdminFormat();
  return (unit: Unit, value: number): string => {
    const text =
      unit.of === 'ms' ? f.ms(value) : unit.of === 'bytes' ? f.bytes(value) : f.number(value);
    return unit.perMinute ? t('valuePerMinute', { value: text }) : text;
  };
}

const MINUTE = 60_000;
/**
 * The window's newest minutes whose rows may not be written yet: not drawn as 0. A node writes its
 * closed minutes every `Yanki:Operations:MetricsFlushIntervalSeconds`, at most 600 s; the screen
 * does not know the value, so this is the longest interval and the minute of the write itself.
 */
const UNSETTLED = 11 * MINUTE;

interface Point {
  readonly at: number;
  readonly value: number;
}

/**
 * The line of a per-minute series: a total writes no row for a minute without events, so the
 * minutes between, before and after the rows are 0; joining the rows alone would draw two single
 * events hours apart as a failure that lasted all day. Only the ends of each gap are added. When
 * the answer was `cut`, nothing is known after its last row.
 */
export function lineOf(
  points: readonly Point[],
  range: { from: number; to: number },
  cut: boolean,
): Point[] {
  const line: Point[] = [];
  let next = Math.ceil(range.from / MINUTE) * MINUTE;
  const zerosTo = (end: number) => {
    if (end >= next) line.push({ at: next, value: 0 });
    if (end > next) line.push({ at: end, value: 0 });
  };
  for (const point of points) {
    zerosTo(point.at - MINUTE);
    line.push(point);
    next = point.at + MINUTE;
  }
  if (!cut) zerosTo(Math.floor(range.to / MINUTE) * MINUTE - UNSETTLED);
  return line;
}

const WIDTH = 600;
const HEIGHT = 160;
const PAD = 4;

/** One node's line over the window: SVG, the platform's own drawing; its numbers in a table too. */
export function Chart({
  name,
  nodeId,
  rows,
  statistic,
  range,
  cut = false,
}: {
  readonly name: string;
  readonly nodeId: string;
  readonly rows: readonly AdminMetricRow[];
  readonly statistic: Statistic;
  readonly range: { from: number; to: number };
  /** The rows end before the window does (`readWindow`). */
  readonly cut?: boolean;
}) {
  const t = useT(adminMessages);
  const f = useAdminFormat();
  const unitText = useUnitText();
  const unit = unitOf(name, statistic);
  const points = rows
    .map((row) => ({ at: Date.parse(row.bucket), value: valueOf(row, statistic) }))
    .filter((point): point is Point => point.value !== undefined)
    .sort((a, b) => a.at - b.at);
  const line = unit.perMinute ? lineOf(points, range, cut) : points;
  const values = line.map((point) => point.value);
  const max = values.length === 0 ? 0 : Math.max(...values);
  const min = values.length === 0 ? 0 : Math.min(...values);
  const last = line.at(-1);
  const top = max > 0 ? max : 1;
  const span = Math.max(1, range.to - range.from);
  const x = (at: number) => PAD + ((at - range.from) / span) * (WIDTH - 2 * PAD);
  const y = (value: number) => HEIGHT - PAD - (value / top) * (HEIGHT - 2 * PAD);
  const path = line
    .map((point) => `${x(point.at).toFixed(1)},${y(point.value).toFixed(1)}`)
    .join(' ');
  const summary = t('chartSummary', {
    node: nodeId,
    statistic: t(`stat_${statistic}`),
    min: unitText(unit, min),
    max: unitText(unit, max),
    last: last === undefined ? t('none') : unitText(unit, last.value),
    count: f.number(points.length),
  });
  return (
    <figure className="flex flex-col gap-1 rounded-md border border-line bg-surface p-3">
      <figcaption className="flex flex-wrap items-baseline gap-x-3 text-sm">
        <span className="font-semibold">{t('chartNode', { node: nodeId })}</span>
        <span className="text-fg-muted">
          {t('chartRange', {
            max: unitText(unit, max),
            last: last === undefined ? t('none') : unitText(unit, last.value),
          })}
        </span>
      </figcaption>
      <svg
        viewBox={`0 0 ${String(WIDTH)} ${String(HEIGHT)}`}
        role="img"
        aria-label={summary}
        className="h-40 w-full"
        preserveAspectRatio="none"
      >
        <line
          x1={PAD}
          x2={WIDTH - PAD}
          y1={HEIGHT - PAD}
          y2={HEIGHT - PAD}
          className="stroke-line"
        />
        <line
          x1={PAD}
          x2={WIDTH - PAD}
          y1={PAD}
          y2={PAD}
          className="stroke-line"
          strokeDasharray="4 4"
        />
        {line.length === 1 && last !== undefined ? (
          <circle cx={x(last.at)} cy={y(last.value)} r={3} className="fill-accent" />
        ) : (
          <polyline
            points={path}
            fill="none"
            className="stroke-accent"
            strokeWidth={2}
            vectorEffect="non-scaling-stroke"
          />
        )}
      </svg>
      <div className="flex justify-between text-xs text-fg-muted">
        <span>{f.time(new Date(range.from).toISOString())}</span>
        <span>{t('chartTop', { value: unitText(unit, top) })}</span>
        <span>{f.time(new Date(range.to).toISOString())}</span>
      </div>
      <details>
        <summary className="cursor-pointer text-sm">{t('chartTable')}</summary>
        <table className="mt-2 text-sm">
          <caption className="sr-only">{summary}</caption>
          <thead>
            <tr>
              <th scope="col" className="pe-4 text-start">
                {t('colMinute')}
              </th>
              <th scope="col" className="text-end">
                {t(`stat_${statistic}`)}
              </th>
            </tr>
          </thead>
          <tbody>
            {points.slice(-120).map((point) => (
              <tr key={point.at}>
                <td className="pe-4">{f.time(new Date(point.at).toISOString())}</td>
                <td className="text-end tabular-nums">{unitText(unit, point.value)}</td>
              </tr>
            ))}
          </tbody>
        </table>
        {points.length > 120 ? (
          <p className="text-sm text-fg-muted">{t('chartTableLatest', { count: 120 })}</p>
        ) : null}
      </details>
    </figure>
  );
}
