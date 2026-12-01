// The day's verdict must never lean the comfortable way: these pin each way a day fails.
import { describe, expect, it } from 'vitest';
import { judgeDay } from '../src/evidence.ts';
import type { DayInput, ReportRow } from '../src/evidence.ts';
import type { JournalEvent } from '../src/journal.ts';
import type { PilotPerson } from '../src/layout.ts';

const people: PilotPerson[] = [
  { ordinal: 0, role: 'admin', name: 'Admin', userId: 'u0', sessionId: 's0' },
  { ordinal: 1, role: 'client', name: 'One', browser: 'msedge', userId: 'u1', sessionId: 's1' },
  { ordinal: 2, role: 'client', name: 'Two', browser: 'chrome', userId: 'u2', sessionId: 's2' },
  { ordinal: 3, role: 'seat', name: 'Three', browser: 'msedge', userId: 'u3', sessionId: 's3' },
];

function row(n: number, patch: Partial<ReportRow> = {}): ReportRow {
  return {
    sessionId: `s${String(n)}`,
    userId: `u${String(n)}`,
    requests: '4',
    auditsCompleted: '1',
    conversationsChecked: '3',
    mismatches: '0',
    failedOperations: '0',
    complete: true,
    ...patch,
  };
}

const open = (ordinal: number): JournalEvent => ({
  at: '2026-12-02T08:00:00.000Z',
  kind: 'alive',
  ordinal,
});

function day(report: DayInput['report'], events: JournalEvent[] = [1, 2, 3].map(open)) {
  return judgeDay({
    day: '2026-12-02',
    readAt: '2026-12-03T01:30:00.000Z',
    final: true,
    people,
    events,
    report,
  });
}

describe('judgeDay', () => {
  it('is clean only when every client and seat completed an audit with nothing wrong', () => {
    const verdict = day({ enabled: true, rows: [row(1), row(2), row(3)] });
    expect(verdict.verdict).toBe('clean');
    expect(verdict.reasons).toEqual([]);
    expect([verdict.signedIn, verdict.covered, verdict.expected]).toEqual([3, 3, 3]);
  });

  it('fails a day on each way a client-day is not covered or not clean', () => {
    const cases: [DayInput['report'], JournalEvent[] | undefined, RegExp][] = [
      // Open in the rig, no row in the report.
      [{ enabled: true, rows: [row(1), row(2)] }, undefined, /seat 3 .* has no row/],
      // Not open at all that day.
      [{ enabled: true, rows: [row(1), row(2)] }, [open(1), open(2)], /seat 3 .* did not run/],
      // A row whose audit never completed, though the server's flag claims complete.
      [
        { enabled: true, rows: [row(1), row(2), row(3, { auditsCompleted: '0' })] },
        undefined,
        /completed no audit/,
      ],
      [{ enabled: true, rows: [row(1), row(2), row(3, { mismatches: 2 })] }, undefined, /mismatch/],
      [
        { enabled: true, rows: [row(1), row(2), row(3, { failedOperations: '1' })] },
        undefined,
        /left failed/,
      ],
      // A second session of the same client that never audited.
      [
        {
          enabled: true,
          rows: [
            row(1),
            row(2),
            row(3),
            row(2, { sessionId: 'x', complete: false, auditsCompleted: 0 }),
          ],
        },
        undefined,
        /without a completed audit/,
      ],
      // Someone else's session (the panel opened by a person) that is not clean.
      [
        {
          enabled: true,
          rows: [row(1), row(2), row(3), row(9, { complete: false, auditsCompleted: 0 })],
        },
        undefined,
        /another session/,
      ],
      [{ enabled: false, rows: [row(1), row(2), row(3)] }, undefined, /audit was off/],
      [{ error: 'connection refused' }, undefined, /could not be read/],
    ];
    for (const [report, events, reason] of cases) {
      const verdict = day(report, events);
      expect(verdict.verdict, String(reason)).toBe('failed');
      expect(verdict.reasons.join('\n')).toMatch(reason);
    }
  });

  it("names the traffic a row judges, counts failures met, lists a problem's take-down", () => {
    const events: JournalEvent[] = [
      ...[1, 2, 3].map(open),
      { at: '2026-12-02T09:00:00.000Z', kind: 'failed-send-seen', ordinal: 1 },
      { at: '2026-12-02T10:00:00.000Z', kind: 'problem', message: 'boom' },
    ];
    const report = { enabled: true, rows: [row(1), row(2), row(3)] };
    const input = { day: '2026-12-02', readAt: 'x', final: true, people, events, report };
    const later = judgeDay({ ...input, firstDay: '2026-12-01' });
    expect(later.coversTrafficOf).toBe('2026-12-01');
    expect(later.failuresMet).toBe(1);
    expect(later.verdict).toBe('clean');
    expect(later.interruptions.join()).toMatch(/problem took the pilot down/);
    expect(judgeDay({ ...input, firstDay: '2026-12-02' }).coversTrafficOf).toBeNull();
  });

  it('says once that the pilot did not run on a day without any event', () => {
    const verdict = day({ enabled: true, rows: [] }, []);
    expect(verdict.verdict).toBe('failed');
    expect(verdict.reasons).toEqual(['the pilot did not run that day']);
  });
});
