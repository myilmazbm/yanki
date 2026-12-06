// Flow F2 (flows.md, m4-web-files): files on the test node, whose fake scanner gives verdicts (the
// product node cannot: a "clean" needs a proven scanner, and the proof needs the antivirus test
// string, never created on a development machine). Choosing several files with a caption, the
// progress per file on a held connection, cancelling one, scanning to clean, the preview, the
// viewer with its next picture, the download (the bytes compared); then a drop that ends harmful
// (nothing to open, for the sender too) and a pasted picture that gets a name.
import { join } from 'node:path';
import { expect, test } from './fixtures.ts';
import { composer, messageRows, startDirectChat, textsOf, timeline } from './chat.ts';
import {
  bytes,
  chooseFiles,
  downloadPath,
  dropFiles,
  filesSettled,
  HARMFUL_MARKER,
  holdParts,
  newestMessage,
  pastePicture,
  picture,
  sha256,
  withOrientation,
} from './files.ts';
import { PEOPLE_FILES } from './people.ts';

const MIB = 1024 * 1024;

test('files: choose, progress, cancel, clean, preview, viewer, download; harmful; paste', async ({
  person,
}, testInfo) => {
  test.setTimeout(150_000);
  const [first, second] = PEOPLE_FILES.verdicts;
  const ada = await person(first, { node: 'test' });
  const bora = await person(second, { node: 'test' });
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, bora.displayName);
  await bora.page.goto(`/chat/${conversationId}`);
  await expect(composer(bora.page, t)).toBeEnabled();

  // The files: a recording over one part, a landscape picture, a photograph taken upright (EXIF
  // orientation 6) and a note Ada will cancel.
  const recording = bytes('kayit.mp4', 9 * MIB, 'video/mp4');
  const landscape = await picture(ada.page, 'manzara.png', 640, 360);
  const upright = withOrientation(
    { ...(await picture(ada.page, 'dikey.jpg', 40, 20, 'image/jpeg')) },
    6,
  );
  const note = bytes('iptal.txt', 3000, 'text/plain');

  // A slow connection: every part waits until the flow lets it go.
  const parts = await holdParts(ada.page);
  const deletes: string[] = [];
  ada.page.on('request', (request) => {
    if (request.method() === 'DELETE' && request.url().includes('/api/v1/uploads/'))
      deletes.push(request.url());
  });

  // The text in the field is the caption.
  await composer(ada.page, t).fill('tatil dosyaları');
  await chooseFiles(ada.page, t, [recording, landscape, upright, note]);
  const tray = ada.page.getByRole('region', { name: t.files('trayLabel') });
  const progress = tray.getByRole('progressbar', {
    name: t.files('progressLabel', { name: 'kayit.mp4' }),
  });
  await expect(progress).toHaveAttribute('aria-valuenow', '0');
  await expect(tray.getByText(t.files('captionNote'))).toBeVisible();
  // Enter does not send the caption alone while its files upload.
  await composer(ada.page, t).press('Enter');
  await expect(composer(ada.page, t)).toHaveValue('tatil dosyaları');

  // Ada removes the note while its part is on its way: it leaves the set, its upload is removed.
  await expect.poll(() => parts.held()).toBeGreaterThan(0);
  await tray.getByRole('button', { name: t.files('removeFile', { name: 'iptal.txt' }) }).click();
  await expect(tray.getByText('iptal.txt')).toHaveCount(0);
  await expect.poll(() => deletes.length).toBeGreaterThan(0);

  // The connection lets every first part go: the recording's (8 of 9 MiB) shows as progress.
  parts.allow(/\/parts\/1$/);
  await expect(progress).toHaveAttribute('aria-valuenow', '88');
  await expect(tray.getByText(t.files('waitingOthers')).first()).toBeVisible();
  parts.release();
  // The set completes, the message is queued with the caption, the field is emptied.
  await expect(composer(ada.page, t)).toHaveValue('');
  await expect(tray).toHaveCount(0);

  // Bora: the message with its caption and three files, scanning, then clean.
  const row = messageRows(bora.page, t, 'tatil dosyaları');
  await expect(row).toBeVisible();
  const files = await filesSettled(bora.api, conversationId, 'ATTACHMENT_STATE_CLEAN');
  expect(files.map((file) => file.name)).toEqual(['kayit.mp4', 'manzara.png', 'dikey.jpg']);
  // The picture's size as the browser read it: the upright photograph is taller than wide.
  expect(files.map((file) => [file.width, file.height])).toEqual([
    [undefined, undefined],
    [640, 360],
    [20, 40],
  ]);
  expect(files.slice(1).every((file) => file.placeholder !== undefined)).toBe(true);
  await expect(row.getByText(t.fileView('clean')).first()).toBeVisible();
  // The previews arrive once their thumbnails are clean.
  await expect
    .poll(
      () =>
        newestMessage(bora.api, conversationId).then((m) =>
          m?.attachments?.every((a) => a.name === 'kayit.mp4' || a.hasPreview === true),
        ),
      { timeout: 30_000 },
    )
    .toBe(true);
  await expect(row.locator('img[src^="blob:"]')).toHaveCount(2);

  // The viewer: the picture's whole file, the next picture with the arrow key, Escape back.
  const opener = row.getByRole('button', {
    name: t.fileView('openPicture', { name: 'manzara.png' }),
  });
  await opener.click();
  const viewer = bora.page.getByRole('dialog', { name: 'manzara.png' });
  await expect(viewer).toBeVisible();
  await expect(
    viewer.getByText(t.fileView('viewerPosition', { index: 1, count: 2 })),
  ).toBeVisible();
  await expect
    .poll(() => viewer.locator('img').evaluate((image: HTMLImageElement) => image.naturalWidth))
    .toBe(640);
  await bora.page.keyboard.press('ArrowRight');
  await expect(bora.page.getByRole('dialog', { name: 'dikey.jpg' })).toBeVisible();
  await bora.page.keyboard.press('Escape');
  await expect(bora.page.getByRole('dialog')).toHaveCount(0);
  await expect(opener).toBeFocused();

  // The download: the same bytes, into the flow's own folder.
  const download = bora.page.waitForEvent('download');
  await row.getByRole('link', { name: t.fileView('downloadFile', { name: 'kayit.mp4' }) }).click();
  const saved = join(testInfo.outputPath(), 'kayit.mp4');
  await (await download).saveAs(saved);
  const { readFileSync } = await import('node:fs');
  expect(sha256(readFileSync(saved))).toBe(sha256(recording.buffer));
  // What was sent: nothing twice (the recording's two parts, the pictures' one each and their
  // thumbnails'), the note's held part at most once more.
  expect(parts.sent()).toBeLessThanOrEqual(2 + 2 + 2 + 1);

  // A drop anywhere in the conversation: one file the (fake) scanner calls harmful. Nobody gets
  // it, Ada included: no preview, no link, the route answers 409.
  await dropFiles(timeline(ada.page, t), [
    bytes('fatura.pdf', 20_000, 'application/pdf', HARMFUL_MARKER),
  ]);
  const harmful = await filesSettled(ada.api, conversationId, 'ATTACHMENT_STATE_HARMFUL');
  for (const view of [ada, bora]) {
    const tile = view.page.getByRole('group', { name: new RegExp(`^fatura\\.pdf, `) });
    await expect(tile.getByText(t.fileView('harmful'))).toBeVisible();
    await expect(tile.getByRole('link')).toHaveCount(0);
    expect(await view.api.status('GET', downloadPath(conversationId, harmful[0]?.id ?? ''))).toBe(
      409,
    );
  }

  // A pasted picture has no name of its own: it gets one, and goes as one message.
  await pastePicture(composer(ada.page, t), await picture(ada.page, 'x.png', 64, 48));
  await expect
    .poll(
      async () => (await newestMessage(bora.api, conversationId))?.attachments?.at(0)?.name ?? '',
    )
    .toMatch(/^Görsel \d{4}-\d{2}-\d{2} \d{6}\.png$/);
});
