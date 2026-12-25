// Flow F2 (flows.md, m4-web-files): files on the test node, whose fake scanner gives verdicts (the
// product node cannot: a "clean" needs a proven scanner, and the proof needs the antivirus test
// string, never created on a development machine). The sender in a hurry (a small file uploaded
// before its caption is typed: it waits for Enter); several files on a held connection with their
// progress, cancelling one (its upload is gone on the server), Enter while they upload (the field
// is free at once, a plain message overtakes the file message), scanning to clean (the verdict is
// held, so both pages show "scanning" first and the verdict arrives live), the preview, the viewer
// with its next picture, the download (the bytes compared); then a drop that ends harmful, seen
// scanning first too (nothing to open, for the sender too) and a pasted picture that gets a name,
// sent with Enter right after the paste.
import { join } from 'node:path';
import { expect, test } from './fixtures.ts';
import type { ServerView } from './fixtures.ts';
import { composer, messageRows, send, startDirectChat, textsOf, timeline } from './chat.ts';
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

/** The newest message's files as the server holds them: `scanning` while it has no verdict. */
async function statesOf(api: ServerView, conversationId: string): Promise<string[]> {
  const files = (await newestMessage(api, conversationId))?.attachments ?? [];
  return files.map((file) =>
    file.state === undefined || file.state === 'ATTACHMENT_STATE_UNSPECIFIED'
      ? 'scanning'
      : file.state,
  );
}

test('files: choose, progress, cancel, clean, preview, viewer, download; harmful; paste', async ({
  person,
  verdicts,
}, testInfo) => {
  test.setTimeout(150_000);
  const [first, second] = PEOPLE_FILES.verdicts;
  const ada = await person(first, { node: 'test' });
  const bora = await person(second, { node: 'test' });
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, bora.displayName);
  await bora.page.goto(`/chat/${conversationId}`);
  await expect(composer(bora.page, t)).toBeEnabled();
  const tray = ada.page.getByRole('region', { name: t.files('trayLabel') });

  // The sender in a hurry: a small file is uploaded before the caption is typed; it waits for
  // the send, and the message carries the whole caption.
  await chooseFiles(ada.page, t, [bytes('acele.txt', 500, 'text/plain')]);
  await expect(tray.getByText(t.files('uploaded'))).toBeVisible();
  await composer(ada.page, t).fill('önce dosya, sonra uzun bir açıklama');
  await composer(ada.page, t).press('Enter');
  await expect(composer(ada.page, t)).toHaveValue('');
  await expect(messageRows(bora.page, t, 'önce dosya, sonra uzun bir açıklama')).toBeVisible();
  const hurried = await newestMessage(bora.api, conversationId);
  expect(hurried?.body).toBe('önce dosya, sonra uzun bir açıklama');
  expect(hurried?.attachments?.map((file) => file.name)).toEqual(['acele.txt']);
  await expect(tray).toHaveCount(0);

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
  // The note's upload, as the page opened it, and what the page's removals were answered.
  let noteUpload = '';
  const deletes: { url: string; status: number }[] = [];
  ada.page.on('response', async (response) => {
    const request = response.request();
    if (request.method() === 'POST' && response.url().endsWith('/api/v1/uploads')) {
      const asked = request.postDataJSON() as { name?: string };
      if (asked.name === 'iptal.txt')
        noteUpload = ((await response.json()) as { upload: { id: string } }).upload.id;
    }
    if (request.method() === 'DELETE' && response.url().includes('/api/v1/uploads/'))
      deletes.push({ url: response.url(), status: response.status() });
  });

  // The files first, the text in the field is the caption when Ada sends.
  await chooseFiles(ada.page, t, [recording, landscape, upright, note]);
  const progress = tray.getByRole('progressbar', {
    name: t.files('progressLabel', { name: 'kayit.mp4' }),
  });
  await expect(progress).toHaveAttribute('aria-valuenow', '0');
  await composer(ada.page, t).fill('tatil dosyaları');

  // Ada removes the note while its part is on its way: it leaves the set, and the server forgets
  // its upload (the page's removal answered, the upload's state then 404).
  await expect.poll(() => parts.held()).toBeGreaterThan(0);
  await expect.poll(() => noteUpload).not.toBe('');
  await tray.getByRole('button', { name: t.files('removeFile', { name: 'iptal.txt' }) }).click();
  await expect(tray.getByText('iptal.txt')).toHaveCount(0);
  await expect
    .poll(
      () => deletes.find((entry) => entry.url.endsWith(`/api/v1/uploads/${noteUpload}`))?.status,
    )
    .toBe(204);
  expect(await ada.api.status('GET', `/api/v1/uploads/${noteUpload}`)).toBe(404);

  // Enter while the uploads run: the field empties at once, the set is outgoing with its caption.
  await composer(ada.page, t).press('Enter');
  await expect(composer(ada.page, t)).toHaveValue('');
  await expect(tray.getByText(t.files('outgoing'))).toBeVisible();
  await expect(tray.getByText('“tatil dosyaları”')).toBeVisible();
  // The field is free: a plain message goes and arrives while the upload still runs.
  await send(ada.page, t, 'dosyalar yolda');
  await expect(messageRows(bora.page, t, 'dosyalar yolda')).toBeVisible();
  expect(parts.held()).toBeGreaterThan(0);

  // The scanner gives no verdict until the flow lets it (the test node's hold): both pages must
  // show "scanning" first and the verdict when it comes, without a reload.
  verdicts.hold();
  // The connection lets every first part go: the recording's (8 of 9 MiB) shows as progress.
  parts.allow(/\/parts\/1$/);
  await expect(progress).toHaveAttribute('aria-valuenow', '88');
  await expect(tray.getByText(t.files('waitingOthers')).first()).toBeVisible();
  parts.release();
  // The set completes and its message is queued with the caption.
  await expect(tray).toHaveCount(0);

  // Bora and Ada: the message with its caption and three files, scanning (the server agrees: no
  // verdict yet), then clean when the verdicts come, on the same pages.
  const row = messageRows(bora.page, t, 'tatil dosyaları');
  const own = messageRows(ada.page, t, 'tatil dosyaları');
  for (const shown of [row, own]) {
    await expect(shown.getByText(t.fileView('scanning'))).toHaveCount(3);
    await expect(shown.getByText(t.fileView('clean'))).toHaveCount(0);
  }
  expect(await statesOf(bora.api, conversationId)).toEqual(['scanning', 'scanning', 'scanning']);
  verdicts.release();
  const files = await filesSettled(bora.api, conversationId, 'ATTACHMENT_STATE_CLEAN');
  expect(files.map((file) => file.name)).toEqual(['kayit.mp4', 'manzara.png', 'dikey.jpg']);
  // The picture's size as the browser read it: the upright photograph is taller than wide.
  expect(files.map((file) => [file.width, file.height])).toEqual([
    [undefined, undefined],
    [640, 360],
    [20, 40],
  ]);
  expect(files.slice(1).every((file) => file.placeholder !== undefined)).toBe(true);
  for (const shown of [row, own]) {
    await expect(shown.getByText(t.fileView('clean'))).toHaveCount(3);
    await expect(shown.getByText(t.fileView('scanning'))).toHaveCount(0);
  }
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
  // it, Ada included: no preview, no link, the route answers 409. Its verdict is held too: both
  // pages show it scanning, then harmful when the verdict comes.
  verdicts.hold();
  await dropFiles(timeline(ada.page, t), [
    bytes('fatura.pdf', 20_000, 'application/pdf', HARMFUL_MARKER),
  ]);
  // Files alone are a message: the send button takes them with an empty field.
  await ada.page.getByRole('button', { name: t.composer('send') }).click();
  const harmfulTile = (view: typeof ada) =>
    view.page.getByRole('group', { name: new RegExp(`^fatura\\.pdf, `) });
  for (const view of [ada, bora])
    await expect(harmfulTile(view).getByText(t.fileView('scanning'))).toBeVisible();
  expect(await statesOf(ada.api, conversationId)).toEqual(['scanning']);
  verdicts.release();
  const harmful = await filesSettled(ada.api, conversationId, 'ATTACHMENT_STATE_HARMFUL');
  for (const view of [ada, bora]) {
    const tile = harmfulTile(view);
    await expect(tile.getByText(t.fileView('harmful'))).toBeVisible();
    await expect(tile.getByText(t.fileView('scanning'))).toHaveCount(0);
    await expect(tile.getByRole('link')).toHaveCount(0);
    expect(await view.api.status('GET', downloadPath(conversationId, harmful[0]?.id ?? ''))).toBe(
      409,
    );
  }

  // A pasted picture has no name of its own: it gets one, and goes as one message. Enter right
  // after the paste (its thumbnail is still being made) is not lost and takes the caption.
  await composer(ada.page, t).fill('ekran görüntüsü');
  await pastePicture(composer(ada.page, t), await picture(ada.page, 'x.png', 64, 48));
  await composer(ada.page, t).press('Enter');
  await expect(composer(ada.page, t)).toHaveValue('');
  // One message carries both: the text as the caption of the pasted picture.
  await expect
    .poll(async () => {
      const newest = await newestMessage(bora.api, conversationId);
      return `${newest?.body ?? ''} | ${newest?.attachments?.at(0)?.name ?? ''}`;
    })
    .toMatch(/^ekran görüntüsü \| Görsel \d{4}-\d{2}-\d{2} \d{6}\.png$/);

  // The viewer over the newest picture stays open while messages push its row out of the list, and
  // steps through the conversation's pictures, not only its message's (m5-fix-web-threads).
  await filesSettled(bora.api, conversationId, 'ATTACHMENT_STATE_CLEAN');
  const shot = messageRows(bora.page, t, 'ekran görüntüsü').getByRole('button', {
    name: /^Görsel|Görsel \d{4}/,
  });
  await shot.click();
  const open = bora.page.getByRole('dialog');
  await expect(open.getByText(t.fileView('viewerPosition', { index: 3, count: 3 }))).toBeVisible();
  for (let index = 1; index <= 40; index += 1) await send(ada.page, t, `ara ${String(index)}`);
  await expect(bora.page.locator('article', { hasText: 'ara 40' })).toBeAttached();
  await expect(shot).toHaveCount(0);
  await expect(open).toBeVisible();
  await bora.page.keyboard.press('ArrowLeft');
  await expect(bora.page.getByRole('dialog', { name: 'dikey.jpg' })).toBeVisible();
  // The picture that opened it is not drawn any more: the focus goes to the messages.
  await bora.page.keyboard.press('Escape');
  await expect(open).toHaveCount(0);
  await expect
    .poll(() => bora.page.evaluate(() => document.activeElement?.closest('[role="feed"]') !== null))
    .toBe(true);
});
