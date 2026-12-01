// Reading the loss-audit report the way an administrator reads it: the admin API with the
// pilot's administrator (seeded user 0), every page of the day, each answer kept as it came.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { sessionToken } from '../../../apps/web/e2e/rig/rig-info.ts';
import type { DayReport, ReportRow } from './evidence.ts';

interface Page {
  readonly day: string;
  readonly enabled: boolean;
  readonly rows: readonly ReportRow[];
  readonly nextCursor?: string | null;
}

export async function readDayReport(
  baseUrl: string,
  secret: string,
  day: string,
  rawDir?: string,
): Promise<DayReport> {
  const token = sessionToken(0, secret);
  const rows: ReportRow[] = [];
  let enabled = true;
  let cursor: string | null = null;
  const stamp = new Date()
    .toISOString()
    .replaceAll(':', '')
    .replace(/\.\d+Z$/, 'Z');
  for (let page = 1; page <= 100; page += 1) {
    const query = new URLSearchParams({ day, limit: '200' });
    if (cursor !== null) query.set('cursor', cursor);
    const response = await fetch(`${baseUrl}/api/v1/admin/loss-audit?${query.toString()}`, {
      headers: { Authorization: `Bearer ${token}` },
      signal: AbortSignal.timeout(30_000),
    });
    const text = await response.text();
    if (rawDir !== undefined) {
      mkdirSync(join(rawDir, day), { recursive: true });
      writeFileSync(
        join(rawDir, day, `${stamp}-p${String(page)}.json`),
        `${JSON.stringify({ status: response.status, body: text }, null, 2)}\n`,
      );
    }
    if (response.status !== 200)
      throw new Error(`GET /api/v1/admin/loss-audit answered ${String(response.status)}`);
    const answer = JSON.parse(text) as Page;
    if (answer.day !== day) throw new Error(`the report answered for ${answer.day}, not ${day}`);
    enabled = enabled && answer.enabled;
    rows.push(...answer.rows);
    cursor = answer.nextCursor ?? null;
    if (cursor === null) return { enabled, rows };
  }
  throw new Error('the report did not end after 100 pages');
}
