// Flow B12 (flows.md): the loss audit, the pilot's proof that nothing was lost (docs/m3-plan.md
// T12, §1.3 line 8), from the app to the panel. A writes to B before B opens the app; B reads and
// answers. Nobody starts an audit by hand: the app's own schedule (src/data/lossAudit.ts) runs it
// after the list is synced. The flow waits for the server's report to show B's completed audit
// (not for a time), then the administrator's screen must say the same for B's row of today.
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import type { ServerView } from './fixtures.ts';
import { messageRows, openFromList, send, startDirectChat, textsOf } from './chat.ts';
import { ADMIN, PEOPLE_L } from './people.ts';

interface LossRow {
  sessionId: string;
  auditsCompleted: number | string;
  conversationsChecked: number | string;
  mismatches: number | string;
  failedOperations: number | string;
  complete: boolean;
}

/** The server's loss audit rows of `sessionIds` for today's UTC day (one page is enough here). */
async function lossRows(server: ServerView, day: string, sessionIds: readonly string[]) {
  const report = await server.get<{ enabled: boolean; rows: LossRow[]; nextCursor?: string }>(
    `/api/v1/admin/loss-audit?day=${day}&limit=200`,
  );
  expect(report.enabled).toBe(true);
  expect(report.nextCursor ?? null).toBeNull();
  return sessionIds.map((id) => {
    const row = report.rows.find((entry) => entry.sessionId === id);
    return row === undefined
      ? null
      : {
          audits: Number(row.auditsCompleted) > 0,
          checked: Number(row.conversationsChecked),
          mismatches: Number(row.mismatches),
          failedOperations: Number(row.failedOperations),
          complete: row.complete,
        };
  });
}

function cells(page: Page, caption: string, sessionId: string) {
  return page
    .getByRole('table', { name: caption })
    .getByRole('row')
    .filter({ hasText: sessionId })
    .getByRole('cell');
}

test('loss audit: who wrote and read completes today’s audit; the panel says what the server says', async ({
  person,
  serverAs,
}) => {
  const day = new Date().toISOString().slice(0, 10);
  const [first, second] = PEOPLE_L.lossAudit;
  const a = await person(first);
  const t = textsOf(a);
  const bName = (
    await (await serverAs(second)).get<{ displayName: string }>('/api/v1/auth/session')
  ).displayName;

  // A writes to B, who has not opened the app yet.
  await startDirectChat(a.page, t, bName);
  await send(a.page, t, 'Kayıp denetimi için ilk satır');
  await send(a.page, t, 've ikincisi');

  // B opens the app, reads both and answers.
  const b = await person(second);
  await openFromList(b.page, t, a.displayName);
  await expect(messageRows(b.page, t, 've ikincisi')).toHaveCount(1);
  await send(b.page, t, 'okudum');
  await expect(messageRows(a.page, t, 'okudum')).toHaveCount(1);

  // The server's report: both sessions completed an audit today; B's compared the conversation
  // it had when its audit ran. No mismatch, no failed send. Waited for, not slept for.
  const admin = await serverAs(ADMIN);
  await expect
    .poll(() => lossRows(admin, day, [a.sessionId, b.sessionId]), {
      timeout: 60_000,
      intervals: [1_000],
    })
    .toEqual([
      {
        audits: true,
        checked: expect.any(Number),
        mismatches: 0,
        failedOperations: 0,
        complete: true,
      },
      { audits: true, checked: 1, mismatches: 0, failedOperations: 0, complete: true },
    ]);

  // The administrator's screen says the same for B's row of today.
  const panel = await person(ADMIN);
  const { page } = panel;
  await page.getByRole('link', { name: t.shell('navAdmin') }).click();
  await page
    .getByRole('navigation', { name: t.admin('panelNav') })
    .getByRole('button', { name: t.admin('screen_lossAudit') })
    .click();
  await expect(page.getByText(t.admin('lossEnabled', { day }))).toBeVisible();
  const row = cells(page, t.admin('lossTitle'), b.sessionId);
  await expect(row.first()).toHaveText(t.admin('lossComplete'));
  // The last three columns: conversations checked, mismatches, failed operations.
  await expect(row.nth(-3)).toHaveText('1');
  await expect(row.nth(-2)).toHaveText('0');
  await expect(row.nth(-1)).toHaveText('0');
});
