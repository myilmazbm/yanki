// Flow F1 (flows.md, m4-web-files): files on the product node, where scanning is off (a development
// machine proves no scanner): every file ends "not scanned". While the policy forbids unscanned
// downloads nothing of the file is asked for or given (no preview, no link, the routes refuse);
// once the administrator allows them, the next connection shows the preview and the link and the
// download works. Then a reload during an upload: the page asks first, and the next page says the
// upload was cancelled and which file to add again; the server has forgotten it.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test } from './fixtures.ts';
import { composer, messageRows, startDirectChat, textsOf } from './chat.ts';
import {
  bytes,
  chooseFiles,
  downloadPath,
  filesSettled,
  holdParts,
  picture,
  sha256,
} from './files.ts';
import { ADMIN, PEOPLE_FILES } from './people.ts';

interface Policy {
  readonly maxFileBytes: string;
  readonly blockedExtensions: string[];
  readonly unscannedDownloadAllowed: boolean;
  readonly revision: string;
}

const POLICY = '/api/v1/admin/files/policy';

test('files not scanned: refused while the policy forbids, served once it allows; a reload', async ({
  person,
  serverAs,
}, testInfo) => {
  test.setTimeout(180_000);
  const [first, second] = PEOPLE_FILES.unscanned;
  const eren = await person(first);
  const fatma = await person(second);
  const admin = await serverAs(ADMIN);
  const t = textsOf(eren);
  const conversationId = await startDirectChat(eren.page, t, fatma.displayName);
  await fatma.page.goto(`/chat/${conversationId}`);
  await expect(composer(fatma.page, t)).toBeEnabled();
  const previews: string[] = [];
  fatma.page.on('request', (request) => {
    if (request.url().includes('/attachments/')) previews.push(request.url());
  });

  const before = await admin.get<Policy>(POLICY);
  expect(before.unscannedDownloadAllowed).toBe(false);
  const photo = await picture(eren.page, 'belge.png', 300, 200);
  await composer(eren.page, t).fill('taranmamış belge');
  await chooseFiles(eren.page, t, [photo]);
  const [file] = await filesSettled(fatma.api, conversationId, 'ATTACHMENT_STATE_NOT_SCANNED');
  if (file === undefined) throw new Error('no file');
  expect(file.hasPreview).toBe(true);

  // Forbidden: the words say so, nothing is offered and nothing of the file is asked for.
  const row = messageRows(fatma.page, t, 'taranmamış belge');
  await expect(row.getByText(t.fileView('notScannedBlocked'))).toBeVisible();
  await expect(row.getByRole('link')).toHaveCount(0);
  await expect(
    row.getByRole('button', { name: t.fileView('openPicture', { name: 'belge.png' }) }),
  ).toHaveCount(0);
  expect(previews).toEqual([]);
  expect(await fatma.api.status('GET', downloadPath(conversationId, file.id))).toBe(409);
  expect(await fatma.api.status('GET', `${downloadPath(conversationId, file.id)}/preview`)).toBe(
    404,
  );

  try {
    // The administrator allows unscanned downloads: the routes serve them at once; the page learns
    // it at its next connection once the node's announcement is refreshed (at most a minute).
    const allowed = await admin.fetch('PUT', POLICY, { ...before, unscannedDownloadAllowed: true });
    expect(allowed.status()).toBe(200);
    expect(await fatma.api.status('GET', downloadPath(conversationId, file.id))).toBe(200);
    // Each try: a new page (a new connection), given a few seconds for its Welcome.
    await expect
      .poll(
        async () => {
          await fatma.page.reload();
          return row
            .getByText(t.fileView('notScannedAllowed'))
            .waitFor({ timeout: 5_000 })
            .then(
              () => true,
              () => false,
            );
        },
        { timeout: 90_000, intervals: [1_000] },
      )
      .toBe(true);
    await expect(row.locator('img[src^="blob:"]')).toHaveCount(1);
    const download = fatma.page.waitForEvent('download');
    await row
      .getByRole('link', { name: t.fileView('downloadFile', { name: 'belge.png' }) })
      .click();
    const saved = join(testInfo.outputPath(), 'belge.png');
    await (await download).saveAs(saved);
    expect(sha256(readFileSync(saved))).toBe(sha256(photo.buffer));
  } finally {
    const stored = await admin.get<Policy>(POLICY);
    await admin.fetch('PUT', POLICY, { ...stored, unscannedDownloadAllowed: false });
  }

  // A reload while an upload runs: the page asks first; the next page cancels and says so.
  const parts = await holdParts(eren.page);
  let opened = '';
  eren.page.on('response', async (response) => {
    if (response.request().method() === 'POST' && response.url().endsWith('/api/v1/uploads'))
      opened = ((await response.json()) as { upload: { id: string } }).upload.id;
  });
  await chooseFiles(eren.page, t, [bytes('yarim.bin', 200_000)]);
  await expect.poll(() => parts.held()).toBe(1);
  let asked = false;
  eren.page.once('dialog', (dialog) => {
    asked = dialog.type() === 'beforeunload';
    void dialog.accept();
  });
  await eren.page.reload();
  expect(asked).toBe(true);
  await expect(eren.page.getByText(t.files('interrupted', { names: 'yarim.bin' }))).toBeVisible();
  await expect.poll(() => eren.api.status('GET', `/api/v1/uploads/${opened}`)).toBe(404);
});
