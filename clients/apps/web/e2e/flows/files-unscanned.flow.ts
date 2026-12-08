// Flow F1 (flows.md, m4-web-files): files on the product node, where scanning is off (a development
// machine proves no scanner): every file ends "not scanned". While the announced policy forbids
// unscanned downloads nothing of the file is asked for until the reader presses "try to download"
// (no preview, no link); the press gets the server's refusal and says it. Once the administrator
// allows them, the same press on the same connection (the announcement it holds is old) brings the
// file; a new connection then shows the preview and the link. Then a reload during an upload: the
// page asks first, and the next page says the upload was cancelled and which file to add again;
// the server has forgotten it.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Download } from '@playwright/test';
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
  const previews: { url: string; method: string; range: string | undefined }[] = [];
  fatma.page.on('request', (request) => {
    if (request.url().includes('/attachments/'))
      previews.push({
        url: request.url(),
        method: request.method(),
        range: request.headers().range,
      });
  });

  const before = await admin.get<Policy>(POLICY);
  expect(before.unscannedDownloadAllowed).toBe(false);
  const photo = await picture(eren.page, 'belge.png', 300, 200);
  await chooseFiles(eren.page, t, [photo]);
  // The uploads part has the file (an Enter before it is there is refused and the text stays).
  await expect(
    eren.page.getByRole('region', { name: t.files('trayLabel') }).getByText('belge.png'),
  ).toBeVisible();
  await composer(eren.page, t).fill('taranmamış belge');
  await composer(eren.page, t).press('Enter');
  // The file's verdict and its thumbnail's are separate checks: the preview's mark is waited for
  // (a thumbnail that never ended "not scanned" fails the wait), not read in passing.
  const [file] = await filesSettled(fatma.api, conversationId, 'ATTACHMENT_STATE_NOT_SCANNED', {
    preview: true,
  });
  if (file === undefined) throw new Error('no file');
  expect(file.hasPreview).toBe(true);

  // Forbidden as announced: the words say so, no preview, no viewer, one action ("try to
  // download"), and nothing of the file is asked for before it is pressed.
  const row = messageRows(fatma.page, t, 'taranmamış belge');
  await expect(row.getByText(t.fileView('notScannedBlocked'))).toBeVisible();
  await expect(row.getByRole('link')).toHaveCount(0);
  await expect(
    row.getByRole('button', { name: t.fileView('openPicture', { name: 'belge.png' }) }),
  ).toHaveCount(0);
  const tryDownload = row.getByRole('button', {
    name: t.fileView('tryDownloadFile', { name: 'belge.png' }),
  });
  await expect(tryDownload).toBeVisible();
  expect(previews).toEqual([]);
  expect(await fatma.api.status('GET', `${downloadPath(conversationId, file.id)}/preview`)).toBe(
    404,
  );
  // The press asks the server once (a ranged read of one byte); its 409 is said on the tile.
  await tryDownload.click();
  await expect(row.getByText(t.fileView('notScannedRefused'))).toBeVisible();
  expect(previews).toHaveLength(1);
  expect(previews[0]?.url).toMatch(new RegExp(`/attachments/${file.id}$`));
  expect(previews[0]?.method).toBe('GET');
  expect(previews[0]?.range).toBe('bytes=0-0');

  try {
    // The administrator allows unscanned downloads. Fatma's connection still holds the old
    // announcement; she presses again on the same page (no reload) and the download arrives
    // once the node applies the change (its own cache may take about 30 s).
    const allowed = await admin.fetch('PUT', POLICY, { ...before, unscannedDownloadAllowed: true });
    expect(allowed.status()).toBe(200);
    let early: Download | undefined;
    await expect
      .poll(
        async () => {
          const download = fatma.page.waitForEvent('download', { timeout: 3_000 });
          await tryDownload.click();
          early = await download.catch(() => undefined);
          return early !== undefined;
        },
        { timeout: 60_000, intervals: [1_000] },
      )
      .toBe(true);
    const first = join(testInfo.outputPath(), 'belge-tried.png');
    await early?.saveAs(first);
    expect(sha256(readFileSync(first))).toBe(sha256(photo.buffer));

    // A new connection learns the policy: the preview and the ordinary download. Each try: a new
    // page, given a few seconds for its Welcome.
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
