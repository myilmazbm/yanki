// What the file flows share (m4-web-files): files the flow makes itself (generated pictures and byte
// patterns; nothing is read from the person's folders), the ways a person hands them over (the
// picker, a drop, a paste), and the server's view of a file message.
import { createHash } from 'node:crypto';
import type { Locator, Page, Route } from '@playwright/test';
import { expect } from './fixtures.ts';
import type { ServerView } from './fixtures.ts';
import type { Texts } from './text.ts';

/** A file as Playwright's file chooser takes it. */
export interface FlowFile {
  readonly name: string;
  readonly mimeType: string;
  readonly buffer: Buffer;
}

/** The harmless marker the test node's fake scanner calls harmful (server/tools/Yanki.TestNode). */
export const HARMFUL_MARKER = 'YANKI-FAKE-HARMFUL-MARKER';

/** `size` bytes of a pattern the flow can check, with `marker` in the middle when given. */
export function bytes(
  name: string,
  size: number,
  mimeType = 'application/octet-stream',
  marker?: string,
): FlowFile {
  const buffer = Buffer.alloc(size);
  for (let i = 0; i < size; i += 1) buffer[i] = (i * 31 + 7) & 255;
  if (marker !== undefined) buffer.write(marker, Math.floor(size / 2), 'ascii');
  return { name, mimeType, buffer };
}

/** A picture the browser draws (a gradient with a mark in one corner), `width` × `height`. */
export async function picture(
  page: Page,
  name: string,
  width: number,
  height: number,
  type: 'image/png' | 'image/jpeg' = 'image/png',
): Promise<FlowFile> {
  const data = await page.evaluate(
    async ({ width, height, type }) => {
      const canvas = new OffscreenCanvas(width, height);
      const context = canvas.getContext('2d');
      if (context === null) throw new Error('no 2d context');
      const gradient = context.createLinearGradient(0, 0, width, height);
      gradient.addColorStop(0, '#1d6fb8');
      gradient.addColorStop(1, '#f2b134');
      context.fillStyle = gradient;
      context.fillRect(0, 0, width, height);
      context.fillStyle = '#c0262d';
      context.fillRect(0, 0, Math.ceil(width / 4), Math.ceil(height / 4));
      const blob = await canvas.convertToBlob({ type, quality: 0.9 });
      return Array.from(new Uint8Array(await blob.arrayBuffer()));
    },
    { width, height, type },
  );
  return { name, mimeType: type, buffer: Buffer.from(data) };
}

/**
 * A JPEG with an EXIF orientation (6: the camera was turned a quarter clockwise): a browser draws it
 * turned, so its declared dimensions are the stored ones swapped. The APP1 segment goes right after
 * the start-of-image marker.
 */
export function withOrientation(jpeg: FlowFile, orientation: number): FlowFile {
  const exif = Buffer.from([
    0xff,
    0xe1,
    0x00,
    0x22, // APP1, length 34
    0x45,
    0x78,
    0x69,
    0x66,
    0x00,
    0x00, // "Exif\0\0"
    0x4d,
    0x4d,
    0x00,
    0x2a,
    0x00,
    0x00,
    0x00,
    0x08, // TIFF, big endian, first IFD at 8
    0x00,
    0x01, // one entry
    0x01,
    0x12,
    0x00,
    0x03,
    0x00,
    0x00,
    0x00,
    0x01,
    0x00,
    orientation,
    0x00,
    0x00, // Orientation
    0x00,
    0x00,
    0x00,
    0x00, // no next IFD
  ]);
  return {
    ...jpeg,
    buffer: Buffer.concat([jpeg.buffer.subarray(0, 2), exif, jpeg.buffer.subarray(2)]),
  };
}

export function sha256(buffer: Buffer): string {
  return createHash('sha256').update(buffer).digest('hex');
}

/** Chooses `files` through the writing field's attach button (the system's file picker). */
export async function chooseFiles(page: Page, t: Texts, files: readonly FlowFile[]): Promise<void> {
  const chooser = page.waitForEvent('filechooser');
  await page
    .getByRole('button', { name: t.composer('attach') })
    .first()
    .click();
  await (await chooser).setFiles([...files]);
}

/** Drops `files` on `target` as a person drags them from the desktop. */
export async function dropFiles(target: Locator, files: readonly FlowFile[]): Promise<void> {
  const transfer = await target.page().evaluateHandle(
    (list) => {
      const data = new DataTransfer();
      for (const file of list)
        data.items.add(new File([new Uint8Array(file.bytes)], file.name, { type: file.mimeType }));
      return data;
    },
    files.map((file) => ({ name: file.name, mimeType: file.mimeType, bytes: [...file.buffer] })),
  );
  await target.dispatchEvent('dragenter', { dataTransfer: transfer });
  await target.dispatchEvent('dragover', { dataTransfer: transfer });
  await target.dispatchEvent('drop', { dataTransfer: transfer });
}

/** Pastes a picture the clipboard holds (no name of its own) into `field`. */
export async function pastePicture(field: Locator, file: FlowFile): Promise<void> {
  await field.evaluate(
    (element, { bytes, mimeType }) => {
      const data = new DataTransfer();
      data.items.add(new File([new Uint8Array(bytes)], 'image.png', { type: mimeType }));
      element.dispatchEvent(
        new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }),
      );
    },
    { bytes: [...file.buffer], mimeType: file.mimeType },
  );
}

/**
 * Holds every part upload of `page` until it is let through (a slow connection, made to measure):
 * the flow sees the progress and can act while a part is on its way. `allow(pattern)` lets the
 * parts whose address matches go, now and from then on; `release()` lets everything go.
 */
export async function holdParts(page: Page): Promise<{
  allow: (pattern: RegExp) => void;
  release: () => void;
  held: () => number;
  sent: () => number;
}> {
  let allowed: RegExp[] = [];
  let waiting: { url: string; go: () => void }[] = [];
  let sent = 0;
  const free = (url: string) => allowed.some((pattern) => pattern.test(url));
  await page.route('**/api/v1/uploads/*/parts/*', async (route: Route) => {
    const url = route.request().url();
    if (!free(url)) await new Promise<void>((go) => waiting.push({ url, go }));
    sent += 1;
    await route.continue();
  });
  const allow = (pattern: RegExp) => {
    allowed = [...allowed, pattern];
    const going = waiting.filter((entry) => free(entry.url));
    waiting = waiting.filter((entry) => !free(entry.url));
    for (const entry of going) entry.go();
  };
  return {
    allow,
    release: () => {
      allow(/./);
    },
    held: () => waiting.length,
    sent: () => sent,
  };
}

export interface ServerAttachment {
  readonly id: string;
  readonly name: string;
  readonly mediaType: string;
  readonly size: string;
  readonly width?: number;
  readonly height?: number;
  readonly placeholder?: string;
  readonly state?: string;
  readonly hasPreview?: boolean;
}

/** The newest message of a conversation as the server holds it, with its files. */
export async function newestMessage(
  api: ServerView,
  conversationId: string,
): Promise<
  { id: string; body?: string; kind?: string; attachments?: ServerAttachment[] } | undefined
> {
  const page = await api.get<{
    messages: { id: string; body?: string; kind?: string; attachments?: ServerAttachment[] }[];
  }>(`/api/v1/conversations/${conversationId}/messages?limit=1`);
  return page.messages.at(-1);
}

/**
 * Waits until the newest message's files are all in `state` (a `AttachmentState` name) and, with
 * `preview`, all have their preview. A file's preview mark is not part of its own verdict: it comes
 * with its thumbnail's own check, as a later change of the message, so a flow that asserts it waits
 * for it here.
 */
export async function filesSettled(
  api: ServerView,
  conversationId: string,
  state: string,
  options: { readonly preview?: boolean } = {},
): Promise<ServerAttachment[]> {
  let files: ServerAttachment[] = [];
  await expect
    .poll(
      async () => {
        files = (await newestMessage(api, conversationId))?.attachments ?? [];
        return (
          files.length > 0 &&
          files.every(
            (file) =>
              file.state === state && (options.preview !== true || file.hasPreview === true),
          )
        );
      },
      { timeout: 30_000 },
    )
    .toBe(true);
  return files;
}

/** The download address of a file of a conversation. */
export function downloadPath(conversationId: string, attachmentId: string): string {
  return `/api/v1/conversations/${conversationId}/attachments/${attachmentId}`;
}

/**
 * Presses `key` (Tab or Shift+Tab) until the focus is on `target` or inside it; fails after `most`
 * presses (the keyboard flow's way, `keyboard.flow.ts`).
 */
export async function moveFocusTo(
  page: Page,
  target: Locator,
  key: 'Tab' | 'Shift+Tab' = 'Tab',
  most = 40,
): Promise<void> {
  for (let press = 0; press < most; press += 1) {
    if (await target.evaluate((element) => element.contains(document.activeElement))) return;
    await page.keyboard.press(key);
  }
  throw new Error(`focus did not reach the target with ${String(most)} presses of ${key}`);
}
