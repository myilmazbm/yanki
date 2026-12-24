// The metrics screen reads a window wider than one answer (docs/admin-api.md "Metriklerde sayfa
// yok") and does not call a level a count per minute.
import type { AdminMetricRow } from '@yanki/core';
import { expect, test } from 'vitest';
import { lineOf, readWindow, unitOf } from '../../src/admin/screens/Metrics.tsx';

const MINUTE = 60_000;
const START = Date.parse('2026-11-30T00:00:00Z');

function row(minute: number, node: string): AdminMetricRow {
  return {
    bucket: new Date(START + minute * MINUTE).toISOString(),
    nodeId: node,
    name: 'ws.connections',
    count: '1',
    sum: minute,
    min: minute,
    max: minute,
  };
}

test('a full answer is read on from its last bucket, whose rows are not counted twice', async () => {
  // Three nodes over 7,000 minutes: 21,000 rows, so three answers of at most 10,000.
  const all = Array.from({ length: 7_000 }, (_, m) => ['a', 'b', 'c'].map((n) => row(m, n))).flat();
  const froms: number[] = [];
  const result = await readWindow((from) => {
    froms.push(from);
    return Promise.resolve(all.filter((r) => Date.parse(r.bucket) >= from).slice(0, 10_000));
  }, START);
  expect(result.cut).toBe(false);
  expect(result.rows).toEqual(all);
  expect(froms).toEqual([START, START + 3_333 * MINUTE, START + 6_666 * MINUTE]);
});

test('a level is a count, a total is per minute, a percentile is one value', () => {
  expect(unitOf('ws.connections', 'sum')).toEqual({ of: 'count', perMinute: false });
  expect(unitOf('files.scan_stuck_calls', 'sum')).toEqual({ of: 'count', perMinute: false });
  expect(unitOf('media.nodes_healthy', 'sum')).toEqual({ of: 'count', perMinute: false });
  expect(unitOf('media.signal_connections', 'sum')).toEqual({ of: 'count', perMinute: false });
  expect(unitOf('media.proxy_failures', 'sum')).toEqual({ of: 'count', perMinute: true });
  expect(unitOf('ws.rate_limited', 'sum')).toEqual({ of: 'count', perMinute: true });
  expect(unitOf('ws.request_ms{type=sendMessage}', 'p99')).toEqual({ of: 'ms', perMinute: false });
});

test('two single events hours apart are two peaks, not a line that lasts all day', () => {
  const at = (minute: number, value: number) => ({ at: START + minute * MINUTE, value });
  const events = [at(60, 1), at(540, 1), at(541, 2)];
  const window = { from: START, to: START + 600 * MINUTE + 5_000 };
  const until = [at(0, 0), at(59, 0), at(60, 1), at(61, 0), at(539, 0), at(540, 1), at(541, 2)];
  // The newest minutes are left open: at the longest write interval (10 min) their rows are still
  // on their way.
  expect(lineOf(events, window, false)).toEqual([...until, at(542, 0), at(589, 0)]);
  expect(lineOf([at(590, 1)], { ...window, from: START + 590 * MINUTE }, false)).toEqual([
    at(590, 1),
  ]);
  // A cut answer says nothing about the minutes after its last row.
  expect(lineOf(events, window, true)).toEqual(until);
});
