// Flow B20 (flows.md): the administrator changes the file limit on the panel's Files screen and a
// user's file is judged by the new limit at once. The user's side is the upload route's answer: a
// size the old limit refused passes the limit (the open succeeds; the flow cancels it), a size
// above the new one is `422 limit_exceeded` (the answer carries no number: a client learns the
// limit from Welcome). The limit is raised (100 → 128 MiB), never lowered, so a flow uploading at
// the same time is not refused because of this one; it is put back at the end.
import { randomUUID } from 'node:crypto';
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { textsOf } from './chat.ts';
import { ADMIN, PEOPLE_F } from './people.ts';

const MIB = 1024 * 1024;
const DEFAULT_POLICY_BYTES = String(100 * MIB);

async function open(person: Person, conversationId: string, size: number): Promise<number> {
  const answer = await person.api.fetch('POST', '/api/v1/uploads', {
    conversationId,
    name: 'kayit.mp4',
    mediaType: 'video/mp4',
    size: String(size),
  });
  // An open that passed is cancelled at once: it would hold a slot of the unsent limit.
  if (answer.status() === 201) {
    const { upload } = (await answer.json()) as { upload: { id: string } };
    expect(await person.api.status('DELETE', `/api/v1/uploads/${upload.id}`)).toBe(204);
  }
  return answer.status();
}

test('admin files: a new limit set on the panel judges the next upload', async ({ person }) => {
  const admin = await person(ADMIN);
  const eda = await person(PEOPLE_F.adminFiles);
  const t = textsOf(admin);
  const { page } = admin;
  const created = await eda.api.post<{ team: { generalChannelId: string } }>('/api/v1/teams', {
    requestId: randomUUID(),
    name: 'Dosya Ekibi',
  });
  const channel = created.team.generalChannelId;

  // Before: the product's default limit (100 MiB) refuses 120 MiB.
  expect(await open(eda, channel, 120 * MIB)).toBe(422);

  const policyUrl = '/api/v1/admin/files/policy';
  const before = await admin.api.get<{ maxFileBytes: string }>(policyUrl);
  expect(before.maxFileBytes).toBe(DEFAULT_POLICY_BYTES);
  try {
    await page.getByRole('link', { name: t.shell('navAdmin') }).click();
    await page
      .getByRole('navigation', { name: t.admin('panelNav') })
      .getByRole('button', { name: t.admin('screen_files') })
      .click();
    await expect(
      page.getByRole('heading', { name: t.admin('filesTitle'), level: 2 }),
    ).toBeVisible();
    await expect(
      page.getByText(t.admin('policySizeIs', { size: '100 MiB', bytes: '104.857.600' })),
    ).toBeVisible();

    // The administrator raises the limit to 128 MiB: the screen says what that asks of the scanner.
    const amount = page.getByRole('textbox', { name: t.admin('policySizeAmount') });
    await amount.fill('128');
    await expect(page.getByText(t.admin('policyRaisedTitle'))).toBeVisible();
    await page.getByRole('button', { name: t.admin('policySave') }).click();
    // In the main region: the same sentence is also in the live region that announces it.
    await expect(page.getByRole('main').getByText(t.admin('policySaved'))).toBeVisible();
    expect((await admin.api.get<{ maxFileBytes: string }>(policyUrl)).maxFileBytes).toBe(
      String(128 * MIB),
    );

    // After: 120 MiB passes the limit, 128 MiB + 1 byte is refused.
    expect(await open(eda, channel, 120 * MIB)).toBe(201);
    expect(await open(eda, channel, 128 * MIB + 1)).toBe(422);

    // The change is in the audit log with the administrator as the one who made it.
    const audit = await admin.api.get<{ rows: { action: string; actorId?: string | null }[] }>(
      '/api/v1/admin/audit-log?action=file_policy.',
    );
    expect(audit.rows.at(0)).toMatchObject({ action: 'file_policy.update', actorId: admin.userId });
  } finally {
    // A write names the revision it is based on (the server refuses an older one with 409).
    const stored = await admin.api.get<{ blockedExtensions: string[]; revision: string }>(
      policyUrl,
    );
    await admin.context.request.put(policyUrl, {
      data: {
        maxFileBytes: DEFAULT_POLICY_BYTES,
        blockedExtensions: stored.blockedExtensions,
        unscannedDownloadAllowed: false,
        revision: stored.revision,
      },
    });
  }
});
