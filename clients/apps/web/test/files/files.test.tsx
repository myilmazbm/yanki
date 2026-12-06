// The file interface (m4-web-files) where a regression would hide: the rule for asking a preview
// or the bytes (state, policy, a 404), a selection of ten and of eleven files, a picture that
// cannot be decoded, a set with one failed file, and what a reload leaves behind.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import type { ChatClient, StoredAttachment } from '@yanki/core';
import { DEFAULT_MESSAGE_LIMITS } from '@yanki/core';
import { UPLOADS_KEY as CORE_UPLOADS_KEY } from '@yanki/core/uploads';
import { DraftStore } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { setLocalePreference } from '@yanki/i18n/web';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { pictureBox } from '../../src/files/box.tsx';
import { UPLOADS_KEY } from '../../src/files/hand.ts';
import type { FilesHost } from '../../src/files/hand.ts';
import { runtimeMessages } from '../../src/files/runtime/messages.ts';
import {
  connectFiles,
  filesRuntime,
  hasOwnName,
  refusalOf,
} from '../../src/files/runtime/runtime.ts';
import { pictureFields } from '../../src/files/runtime/thumbnail.ts';
import { FilesTray } from '../../src/files/runtime/Tray.tsx';
import { shownName as lazyShownName } from '../../src/files/size.ts';
import { AttachmentList } from '../../src/files/view/AttachmentList.tsx';
import { asksPreview, canDownload } from '../../src/files/view/rule.ts';
import { shownName } from '../../src/text/plainText.ts';
import * as timeline from '../timeline/chat.tsx';

const CONVERSATION = timeline.CONVERSATION;

// The first load's side of the lazy part, as `hand.ts` hands it over.
let testHost: FilesHost | null = null;
let stopFiles: (cancel: boolean) => Promise<void> = () => Promise.resolve();
connectFiles({
  host: () => testHost,
  take: () => [],
  subscribe: () => () => undefined,
  setStopper: (stop) => {
    stopFiles = stop;
  },
});
const LAYOUT = { list: 'list', tile: 'tile', line: 'line' };

function attachment(patch: Partial<StoredAttachment> = {}): StoredAttachment {
  return {
    id: '0193a2b4-0000-7000-8000-0000000000f1',
    name: 'foto.jpg',
    mediaType: 'image/jpeg',
    size: 2048,
    width: 640,
    height: 480,
    placeholder: 'LEHV6nWB2yk8pyo0adR*.7kCMdnj',
    hasPreview: true,
    ...patch,
  };
}

beforeEach(() => {
  setLocalePreference('tr');
  // jsdom draws nothing on a canvas: the placeholder is skipped quietly.
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(null);
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  setLocalePreference('system');
});

test('the copies the first load keeps of lazy rules stay equal to theirs', () => {
  expect(UPLOADS_KEY).toBe(CORE_UPLOADS_KEY);
  const name = 'fatura‮gpj.exe⁦x';
  expect(lazyShownName(name)).toBe(shownName(name));
  expect(shownName(name)).toBe('fatura_gpj.exe_x');
  // A picture's box: fitted into 320 px, the ratio kept; a file without dimensions is a tile.
  expect(pictureBox({ width: 4000, height: 3000 })).toEqual({ width: 320, ratio: 320 / 240 });
  expect(pictureBox({})).toBeUndefined();
});

test.each([
  // state, hasPreview, policy allows unscanned → asks the preview, may download
  [1, true, false, true, true], // clean
  [1, false, false, false, true], // clean without a thumbnail
  [undefined, true, false, false, false], // scanning, policy forbids: wait for the verdict
  [undefined, true, true, true, false], // scanning, policy allows: a not-scanned thumbnail is served
  [2, false, true, false, false], // harmful: nothing, for anyone
  [3, false, true, false, false], // could not be scanned: nothing
  [4, true, false, false, false], // not scanned, policy forbids
  [4, true, true, true, true], // not scanned, policy allows
] as const)(
  'state %s, preview %s, unscanned allowed %s: preview %s, download %s',
  (state, hasPreview, allowed, preview, download) => {
    const file = attachment({ ...(state === undefined ? {} : { state }), hasPreview });
    expect(asksPreview(file, allowed)).toBe(preview);
    expect(canDownload(file, allowed)).toBe(download);
  },
);

test('a preview is asked once its rule allows it, and a 404 is final for the view', async () => {
  const fetch = vi.fn((_url: string) => Promise.resolve(new Response('', { status: 404 })));
  vi.stubGlobal('fetch', fetch);
  const chat = new timeline.FakeChat();
  const list = (files: StoredAttachment[]) => (
    <AttachmentList
      layout={LAYOUT}
      box={pictureBox}
      conversationId={CONVERSATION}
      attachments={files}
      tabIndex={0}
    />
  );
  // Scanning on a node that does not allow unscanned files, then harmful: nothing is asked, and a
  // harmful file offers nothing to open, to its sender too.
  const view = render(list([attachment()]), { wrapper: timeline.providers(chat) });
  view.rerender(list([attachment({ state: 2, hasPreview: false })]));
  expect(fetch).not.toHaveBeenCalled();
  expect(screen.queryByRole('link')).toBeNull();
  expect(screen.queryByRole('button')).toBeNull();
  view.unmount();

  // Clean: the preview is asked; its 404 is remembered, so the tile drawn again asks nothing.
  const clean = render(list([attachment({ state: 1 })]), { wrapper: timeline.providers(chat) });
  await waitFor(() => {
    expect(fetch).toHaveBeenCalledTimes(1);
  });
  expect(String(fetch.mock.calls[0]?.[0])).toMatch(/\/attachments\/[0-9a-f-]+\/preview$/);
  expect(screen.getByRole('link').getAttribute('href')).toMatch(/\/attachments\/[0-9a-f-]+$/);
  clean.unmount();
  render(list([attachment({ state: 1 })]), { wrapper: timeline.providers(chat) });
  await act(() => Promise.resolve());
  expect(fetch).toHaveBeenCalledTimes(1);
});

test('a pasted picture keeps its own name; only a nameless one gets the generated name', () => {
  expect(hasOwnName('tatil.jpg')).toBe(true);
  for (const generic of ['', ' ', 'image.png', 'Image.JPG', 'image.jpeg'])
    expect(hasOwnName(generic)).toBe(false);
});

test('ten files are one message; eleven, an empty file or one over the limit are refused first', () => {
  const file = (size = 1, name = 'a.txt') => new File([new Uint8Array(size)], name);
  const ten = Array.from({ length: 10 }, () => file());
  expect(refusalOf(ten, 4, 100)).toBeUndefined();
  expect(refusalOf([...ten, file()], 4, 100)).toEqual({ reason: 'too-many-files' });
  expect(refusalOf([file(0, 'boş.txt')], 4, 100)).toEqual({
    reason: 'empty-file',
    name: 'boş.txt',
  });
  expect(refusalOf([file(101, 'büyük.bin')], 4, 100)).toEqual({
    reason: 'file-too-large',
    name: 'büyük.bin',
  });
  expect(refusalOf([file()], 3, 100)).toEqual({ reason: 'feature-level' });
});

/** An image element whose header says `width` × `height` (or that cannot be read: `null`). */
function stubPictureHeader(size: { width: number; height: number } | null): void {
  vi.stubGlobal(
    'URL',
    class extends URL {
      static override createObjectURL(): string {
        return 'blob:x';
      }
      static override revokeObjectURL(): void {
        // Nothing held.
      }
    },
  );
  vi.stubGlobal(
    'Image',
    class {
      onload: (() => void) | null = null;
      onerror: (() => void) | null = null;
      naturalWidth = size?.width ?? 0;
      naturalHeight = size?.height ?? 0;
      removeAttribute(): void {
        // Nothing held.
      }
      set src(_url: string) {
        queueMicrotask(() => {
          if (size === null) this.onerror?.();
          else this.onload?.();
        });
      }
    },
  );
}

test('a picture the browser cannot decode goes without a preview', async () => {
  const decode = vi.fn(() =>
    Promise.reject(new DOMException('The source image could not be decoded.')),
  );
  vi.stubGlobal('createImageBitmap', decode);
  // Its header reads, its pixels do not.
  stubPictureHeader({ width: 640, height: 480 });
  expect(
    await pictureFields(new File([new Uint8Array(10)], 'x.heic', { type: 'image/heic' })),
  ).toEqual({});
  expect(decode).toHaveBeenCalledTimes(1);
  // Its header does not read either.
  stubPictureHeader(null);
  expect(
    await pictureFields(new File([new Uint8Array(10)], 'y.heic', { type: 'image/heic' })),
  ).toEqual({});
  // Not a picture: not even tried.
  expect(await pictureFields(new File(['x'], 'a.svg', { type: 'image/svg+xml' }))).toEqual({});
  // A small file of very many pixels (a scan, a map) is never decoded: its box goes, no thumbnail.
  stubPictureHeader({ width: 20_000, height: 20_000 });
  expect(
    await pictureFields(new File([new Uint8Array(10)], 'harita.png', { type: 'image/png' })),
  ).toEqual({ width: 20_000, height: 20_000 });
  expect(decode).toHaveBeenCalledTimes(1);
});

/** A chat client with what the upload module reads, and a small upload server behind `fetch`. */
function filesHost(kv = new Map<string, string>()): {
  host: FilesHost;
  requests: string[];
  sends: unknown[];
} {
  const requests: string[] = [];
  const sends: unknown[] = [];
  const store = {
    get: (key: string) => Promise.resolve(kv.get(key)),
    set: (key: string, value: string) => {
      kv.set(key, value);
      return Promise.resolve();
    },
    delete: (key: string) => {
      kv.delete(key);
      return Promise.resolve();
    },
    keys: () => Promise.resolve([...kv.keys()]),
  };
  const state = { featureLevel: 4, limits: DEFAULT_MESSAGE_LIMITS };
  const client = {
    store: { getState: () => state, subscribe: () => () => undefined },
    outbox: { list: () => [] },
    addPendingWork: () => () => undefined,
    send: (...args: unknown[]) => {
      sends.push(args);
      return Promise.resolve('0193a2b4-0000-7000-a000-00000000ffff');
    },
  } as unknown as ChatClient;
  let next = 0;
  const uploads = new Map<string, { size: number; name: string; mediaType: string }>();
  const json = (status: number, body: unknown) =>
    Promise.resolve(new Response(JSON.stringify(body), { status }));
  vi.stubGlobal('fetch', (url: string, init: RequestInit) => {
    const path = new URL(url).pathname;
    requests.push(`${init.method ?? 'GET'} ${path}`);
    const id = /uploads\/([^/]+)/.exec(path)?.[1] ?? '';
    const upload = (completed: boolean) => {
      const u = uploads.get(id) ?? { size: 1, name: 'x', mediaType: 'text/plain' };
      return {
        upload: {
          id,
          conversationId: CONVERSATION,
          mediaType: u.mediaType,
          size: String(u.size),
          partBytes: 8_388_608,
          receivedParts: completed ? [1] : [],
          ...(completed
            ? {
                completed: true,
                attachment: { id, name: u.name, mediaType: u.mediaType, size: String(u.size) },
              }
            : {}),
        },
      };
    };
    if (init.method === 'POST' && path === '/api/v1/uploads') {
      const body = JSON.parse(init.body as string) as {
        name: string;
        size: string;
        mediaType: string;
      };
      if (body.name === 'kötü.txt')
        return json(400, { title: 'x', status: 400, detail: 'x', code: 'bad_request' });
      const made = `0193a2b4-0000-7000-b000-${String(++next).padStart(12, '0')}`;
      uploads.set(made, { size: Number(body.size), name: body.name, mediaType: body.mediaType });
      return json(201, { upload: { ...upload(false).upload, id: made, size: body.size } });
    }
    if (init.method === 'PUT') return Promise.resolve(new Response(null, { status: 204 }));
    if (init.method === 'POST') return json(200, upload(true));
    if (init.method === 'DELETE') return Promise.resolve(new Response(null, { status: 204 }));
    return json(200, upload(false));
  });
  const drafts = new DraftStore({ kv: store, saveDelayMs: 0 });
  return { host: { client, kv: store, drafts }, requests, sends };
}

function tray() {
  return (
    <FilesTray
      target={{ conversationId: CONVERSATION }}
      caption=""
      mentions={{ userIds: [], everyone: false }}
      draft=""
      onCaptionSent={() => undefined}
      onBusy={() => undefined}
    />
  );
}

test('a set with one failed file stays in the field with "try again" and "remove"', async () => {
  const { host, sends } = filesHost();
  testHost = host;
  const runtime = filesRuntime();
  if (runtime === null) throw new Error('no runtime');
  const t = createTranslator(runtimeMessages, 'tr');
  render(tray(), { wrapper: timeline.providers(new timeline.FakeChat()) });
  act(() => {
    runtime.take([
      {
        target: { conversationId: CONVERSATION },
        files: [new File(['iyi'], 'iyi.txt', { type: 'text/plain' }), new File(['k'], 'kötü.txt')],
        pasted: false,
      },
    ]);
  });
  await screen.findByText(t('failedRejected'));
  expect(screen.getByText(t('waitingOthers'))).toBeTruthy();
  expect(screen.getByRole('button', { name: t('retryFile', { name: 'kötü.txt' }) })).toBeTruthy();
  // Removing the failed file sends the set with the file that made it.
  act(() => {
    screen.getByRole('button', { name: t('removeFile', { name: 'kötü.txt' }) }).click();
  });
  await waitFor(() => {
    expect(sends).toHaveLength(1);
  });
  await stopFiles(false);
});

test('after a reload the unfinished uploads are cancelled and the field says which files', async () => {
  const kv = new Map([
    [
      UPLOADS_KEY,
      JSON.stringify([
        { c: CONVERSATION, f: [{ n: 'rapor.pdf', u: '0193a2b4-0000-7000-b000-000000000001' }] },
      ]),
    ],
  ]);
  const { host, requests } = filesHost(kv);
  testHost = host;
  render(tray(), { wrapper: timeline.providers(new timeline.FakeChat()) });
  const t = createTranslator(runtimeMessages, 'tr');
  await screen.findByText(t('interrupted', { names: 'rapor.pdf' }));
  expect(requests).toContain('DELETE /api/v1/uploads/0193a2b4-0000-7000-b000-000000000001');
  expect(kv.has(UPLOADS_KEY)).toBe(false);
  await stopFiles(false);
});
