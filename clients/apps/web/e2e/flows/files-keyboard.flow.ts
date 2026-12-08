// Flow F3 (flows.md, m4-web-files): files by keyboard alone, in English, on the test node. Carl
// writes a caption, reaches the attach button with Tab, refuses eleven files, chooses two and sends
// them with Enter from the field; once
// they are clean he reaches the picture with the timeline's keys, opens the viewer, zooms, closes it
// with Escape (the focus comes back), and downloads the other file with Enter.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { FileChooser } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { composer, send, startDirectChat, textsOf, timeline, turkishOnScreen } from './chat.ts';
import { bytes, filesSettled, moveFocusTo, newestMessage, picture, sha256 } from './files.ts';
import { PEOPLE_FILES } from './people.ts';
import { turkishOnlyPhrases } from './text.ts';

test('files by keyboard alone, in English', async ({ person }, testInfo) => {
  test.setTimeout(120_000);
  const [first, second] = PEOPLE_FILES.keyboard;
  const carl = await person(first, { node: 'test', locale: 'en' });
  const dana = await person(second, { node: 'test', locale: 'en' });
  const t = textsOf(carl);
  // Dana starts the conversation (with the mouse); Carl only opens its address.
  const conversationId = await startDirectChat(dana.page, t, carl.displayName);
  await send(dana.page, t, 'send me the harbour picture');
  const { page } = carl;
  await page.goto(`/chat/${conversationId}`);
  const field = composer(page, t);
  await expect(field).toBeEnabled();
  // The file chooser is watched from the start: Playwright turns its interception on with the
  // first listener, and a key press can open the chooser before a listener added just then is on.
  const choosers: FileChooser[] = [];
  page.on('filechooser', (opened) => choosers.push(opened));
  const nextChooser = async (): Promise<FileChooser> => {
    await expect.poll(() => choosers.length).toBeGreaterThan(0);
    const opened = choosers.shift();
    if (opened === undefined) throw new Error('no file chooser');
    return opened;
  };
  const uploads: string[] = [];
  page.on('request', (request) => {
    if (request.method() === 'POST' && request.url().endsWith('/api/v1/uploads'))
      uploads.push(request.url());
  });

  // Eleven files: refused before anything is opened, with the reason.
  const attach = page.getByRole('button', { name: t.composer('attach') });
  await moveFocusTo(page, attach);
  const tooMany = page.waitForEvent('filechooser');
  await page.keyboard.press('Enter');
  await (
    await tooMany
  ).setFiles(
    Array.from({ length: 11 }, (_, index) => bytes(`n${String(index)}.txt`, 10, 'text/plain')),
  );
  await expect(page.getByText(t.files('refusedTooMany'))).toBeVisible();
  expect(uploads).toHaveLength(0);

  // The caption, then the files.
  const harbour = await picture(page, 'harbour.png', 800, 600);
  const notes = bytes('notes.txt', 50_000, 'text/plain');
  await moveFocusTo(page, field);
  await page.keyboard.type('the harbour and my notes');
  await moveFocusTo(page, attach, 'Shift+Tab');
  await page.keyboard.press('Enter');
  await (await nextChooser()).setFiles([harbour, notes]);
  // Back to the field, Enter: the files go with the text.
  await moveFocusTo(page, field);
  await page.keyboard.press('Enter');
  await expect(field).toHaveValue('');
  // On the server: both files clean, then the picture's preview mark, which comes with its
  // thumbnail's own check as a later change of the message (the last one it gets; the notes have
  // no thumbnail).
  const files = await filesSettled(carl.api, conversationId, 'ATTACHMENT_STATE_CLEAN');
  expect(files.map((file) => file.name)).toEqual(['harbour.png', 'notes.txt']);
  await expect
    .poll(
      async () =>
        (await newestMessage(carl.api, conversationId))?.attachments?.find(
          (file) => file.name === 'harbour.png',
        )?.hasPreview,
      { timeout: 30_000 },
    )
    .toBe(true);
  // One message: the text is the files' caption, not a message of its own.
  expect((await newestMessage(carl.api, conversationId))?.body).toBe('the harbour and my notes');

  // Carl's own page draws the picture's open button only once it holds the message as stored (its
  // Ack) and the picture clean, both delivered to the page, not read from the server as above; the
  // preview is drawn last. The keys below are pressed once the page shows all of it. No row is
  // active before the feed takes the focus, so the button is still out of the tab order here.
  const pictureButton = page.getByRole('button', {
    name: t.fileView('openPicture', { name: 'harbour.png' }),
  });
  await expect(pictureButton).toHaveCount(1, { timeout: 30_000 });
  await expect(pictureButton.locator('img[src^="blob:"]')).toHaveCount(1);
  const link = page.getByRole('link', { name: t.fileView('downloadFile', { name: 'notes.txt' }) });
  await expect(link).toHaveCount(1);

  // The picture, reached with the timeline's keys: the feed, End (the newest row: its controls
  // join the tab order), then Tab.
  const feed = timeline(page, t);
  await moveFocusTo(page, feed, 'Shift+Tab');
  await page.keyboard.press('End');
  const open = pictureButton.and(page.locator(':not([tabindex="-1"])'));
  await expect(open).toHaveCount(1);
  await moveFocusTo(page, open);
  await page.keyboard.press('Enter');
  const viewer = page.getByRole('dialog', { name: 'harbour.png' });
  await expect(viewer).toBeVisible();
  const zoomOut = viewer.getByRole('button', { name: t.fileView('viewerZoomOut') });
  await expect(zoomOut).toBeDisabled();
  await page.keyboard.press('+');
  await expect(zoomOut).toBeEnabled();
  await page.keyboard.press('0');
  await expect(zoomOut).toBeDisabled();
  await page.keyboard.press('Escape');
  await expect(viewer).toHaveCount(0);
  await expect(open).toBeFocused();

  // The other file's download, with Enter.
  await moveFocusTo(page, link);
  const download = page.waitForEvent('download');
  await page.keyboard.press('Enter');
  const saved = join(testInfo.outputPath(), 'notes.txt');
  await (await download).saveAs(saved);
  expect(sha256(readFileSync(saved))).toBe(sha256(notes.buffer));

  // Every text Carl saw is English.
  expect(await turkishOnScreen(page, turkishOnlyPhrases())).toEqual([]);
});
