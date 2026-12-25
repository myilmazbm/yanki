// The file interface (m4-web-files) where a regression would hide: the rule for asking a preview
// or the bytes (state, policy, a 404), a selection of ten and of eleven files, a picture that
// cannot be decoded, a set with one failed file, and what a reload leaves behind.
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { ChatClient, MessageQuery, StoredAttachment } from '@yanki/core';
import { DEFAULT_MESSAGE_LIMITS, MemoryStorage } from '@yanki/core';
import { UPLOADS_KEY as CORE_UPLOADS_KEY } from '@yanki/core/uploads';
import { createFormatters, createTranslator } from '@yanki/i18n';
import { setLocalePreference } from '@yanki/i18n/web';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { pictureBox } from '../../src/files/box.tsx';
import {
  filesBridge,
  sendFiles,
  setFilesHost,
  stopFiles,
  UPLOADS_KEY,
} from '../../src/files/hand.ts';
import type { FilesHost, Sending } from '../../src/files/hand.ts';
import { runtimeMessages } from '../../src/files/runtime/messages.ts';
import { viewMessages } from '../../src/files/view/messages.ts';
import {
  connectFiles,
  filesRuntime,
  hasOwnName,
  refusalOf,
} from '../../src/files/runtime/runtime.ts';
import { pictureFields } from '../../src/files/runtime/thumbnail.ts';
import { FilesTray } from '../../src/files/runtime/Tray.tsx';
import { formatSize, shownName as lazyShownName } from '../../src/files/size.ts';
import { AttachmentList } from '../../src/files/view/AttachmentList.tsx';
import { PictureViewer } from '../../src/files/viewer/Viewer.tsx';
import { asksPreview, canDownload } from '../../src/files/view/rule.ts';
import { shownName } from '../../src/text/plainText.ts';
import * as timeline from '../timeline/chat.tsx';

const CONVERSATION = timeline.CONVERSATION;

// The first load's side of the lazy part, as `Attach.tsx` hands it over when the part loads.
connectFiles(filesBridge);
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

test('a file not scanned under a forbidding policy: nothing is asked until "try to download"', async () => {
  const fetch = vi.fn((_url: string, _init?: RequestInit) =>
    Promise.resolve(new Response('', { status: 409 })),
  );
  vi.stubGlobal('fetch', fetch);
  const tv = createTranslator(viewMessages, 'tr');
  render(
    <AttachmentList
      layout={LAYOUT}
      box={pictureBox}
      conversationId={CONVERSATION}
      attachments={[attachment({ state: 4 })]}
      tabIndex={0}
    />,
    { wrapper: timeline.providers(new timeline.FakeChat()) },
  );
  await act(() => Promise.resolve());
  // No preview, no viewer, no link: the one action, and nothing asked before it is pressed.
  expect(fetch).not.toHaveBeenCalled();
  expect(screen.queryByRole('link')).toBeNull();
  expect(
    screen.queryByRole('button', { name: tv('openPicture', { name: 'foto.jpg' }) }),
  ).toBeNull();
  act(() => {
    screen.getByRole('button', { name: tv('tryDownloadFile', { name: 'foto.jpg' }) }).click();
  });
  // One ranged read of the first byte; the server refuses, the tile says so.
  await screen.findByText(tv('notScannedRefused'), { exact: false });
  expect(fetch).toHaveBeenCalledTimes(1);
  expect(String(fetch.mock.calls[0]?.[0])).toMatch(/\/attachments\/[0-9a-f-]+$/);
  expect(new Headers(fetch.mock.calls[0]?.[1]?.headers).get('Range')).toBe('bytes=0-0');
});

test('"try to download" allowed now: one probe for two presses, the download starts, the tile says so', async () => {
  let answer: (response: Response) => void = () => undefined;
  const fetch = vi.fn(
    (_url: string, _init?: RequestInit) =>
      new Promise<Response>((resolve) => {
        answer = resolve;
      }),
  );
  vi.stubGlobal('fetch', fetch);
  const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
  const tv = createTranslator(viewMessages, 'tr');
  render(
    <AttachmentList
      layout={LAYOUT}
      box={pictureBox}
      conversationId={CONVERSATION}
      attachments={[attachment({ state: 4 })]}
      tabIndex={0}
    />,
    { wrapper: timeline.providers(new timeline.FakeChat()) },
  );
  const button = screen.getByRole('button', { name: tv('tryDownloadFile', { name: 'foto.jpg' }) });
  act(() => {
    button.click();
  });
  act(() => {
    button.click();
  });
  expect(button.textContent).toBe(tv('tryDownloadChecking'));
  expect(fetch).toHaveBeenCalledTimes(1);
  expect(new Headers(fetch.mock.calls[0]?.[1]?.headers).get('Range')).toBe('bytes=0-0');
  await act(async () => {
    answer(new Response('x', { status: 206 }));
    await Promise.resolve();
  });
  await screen.findByText(tv('notScannedStarted'), { exact: false });
  expect(click).toHaveBeenCalledTimes(1);
  expect(button.textContent).toBe(tv('tryDownload'));
  click.mockRestore();
});

test('a pasted picture keeps its own name; only a nameless one gets the generated name', () => {
  expect(hasOwnName('tatil.jpg')).toBe(true);
  for (const generic of ['', ' ', 'image.png', 'Image.JPG', 'image.jpeg'])
    expect(hasOwnName(generic)).toBe(false);
});

test('ten files are one message; eleven, an empty file or one over the ceiling are refused first', () => {
  const file = (size = 1, name = 'a.txt') => new File([new Uint8Array(size)], name);
  // Only the size is read: a file of that size need not exist.
  const sized = (size: number, name: string) => ({ size, name }) as File;
  const ten = Array.from({ length: 10 }, () => file());
  expect(refusalOf(ten, 4)).toBeUndefined();
  expect(refusalOf([...ten, file()], 4)).toEqual({ reason: 'too-many-files' });
  expect(refusalOf([file(0, 'boş.txt')], 4)).toEqual({ reason: 'empty-file', name: 'boş.txt' });
  // Over the announced 100 MiB but under M4's 128 MiB: the server's answer decides (it may be
  // newer than the announcement); over the ceiling: refused here.
  expect(refusalOf([sized(110 * 1024 * 1024, 'orta.bin')], 4)).toBeUndefined();
  expect(refusalOf([sized(134_217_729, 'büyük.bin')], 4)).toEqual({
    reason: 'file-too-large',
    name: 'büyük.bin',
  });
  expect(refusalOf([file()], 3)).toEqual({ reason: 'feature-level' });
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

/**
 * A chat client with what the upload module reads, and a small upload server behind `fetch`. Parts
 * wait for `parts` when given (a slow line); a file named "kötü.txt" is refused when opened.
 */
function filesHost(
  options: {
    kv?: Map<string, string>;
    parts?: Promise<void>;
    maxFileBytes?: number;
    /** Answers a part instead of the server (each call), when it returns something. */
    part?: () => Promise<Response> | undefined;
  } = {},
): {
  host: FilesHost;
  requests: string[];
  /** The captions of the file messages queued, in order. */
  sends: string[];
} {
  const kv = options.kv ?? new Map<string, string>();
  const requests: string[] = [];
  const sends: string[] = [];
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
  const state = {
    featureLevel: 4,
    limits: { ...DEFAULT_MESSAGE_LIMITS, maxFileBytes: options.maxFileBytes ?? 104_857_600 },
  };
  const client = {
    store: { getState: () => state, subscribe: () => () => undefined },
    outbox: { list: () => [] },
    addPendingWork: () => () => undefined,
    send: (_conversation: string, caption: string) => {
      sends.push(caption);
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
      if (body.name.startsWith('sınır'))
        return json(422, { title: 'x', status: 422, detail: 'x', code: 'limit_exceeded' });
      const made = `0193a2b4-0000-7000-b000-${String(++next).padStart(12, '0')}`;
      uploads.set(made, { size: Number(body.size), name: body.name, mediaType: body.mediaType });
      return json(201, { upload: { ...upload(false).upload, id: made, size: body.size } });
    }
    const answered = init.method === 'PUT' ? options.part?.() : undefined;
    if (answered !== undefined) return answered;
    if (init.method === 'PUT')
      return (options.parts ?? Promise.resolve()).then(() => new Response(null, { status: 204 }));
    if (init.method === 'POST') return json(200, upload(true));
    if (init.method === 'DELETE') return Promise.resolve(new Response(null, { status: 204 }));
    return json(200, upload(false));
  });
  return { host: { client, kv: store }, requests, sends };
}

const FIELD = { conversationId: CONVERSATION };
const t = createTranslator(runtimeMessages, 'tr');
const text = (name: string, body = name) => new File([body], name, { type: 'text/plain' });

/** The runtime of a fresh host, its field drawn; `has` is what the field was last told. */
function field(options: Parameters<typeof filesHost>[0] = {}) {
  const made = filesHost(options);
  setFilesHost(made.host);
  const runtime = filesRuntime();
  if (runtime === null) throw new Error('no runtime');
  const told: boolean[] = [];
  render(<FilesTray target={FIELD} onFiles={(has) => told.push(has)} />, {
    wrapper: timeline.providers(new timeline.FakeChat()),
  });
  const choose = (...files: File[]) => {
    act(() => {
      runtime.take([{ target: FIELD, files, pasted: false }]);
    });
  };
  return { ...made, runtime, choose, has: () => told.at(-1) };
}

/** What the composer hands over when the person sends: the text, and how it comes back. */
function sending(caption: string): Sending & { backs: () => number } {
  let backs = 0;
  return {
    caption,
    back: () => {
      backs += 1;
    },
    backs: () => backs,
  };
}

afterEach(async () => {
  await stopFiles(false);
  setFilesHost(null);
});

test('a draft set waits for the send; the oldest carries the caption; then text goes alone', async () => {
  const { runtime, choose, sends, has } = field();
  choose(text('a.txt'));
  choose(text('b.txt'));
  await waitFor(() => {
    expect(screen.getAllByText(t('uploaded'))).toHaveLength(2);
  });
  // Uploaded, held: nothing is queued until the person sends; the field may send files alone.
  expect(sends).toEqual([]);
  expect(has()).toBe(true);
  expect(runtime.sender.hasPending()).toBe(true);

  act(() => {
    expect(sendFiles(FIELD, sending('iki dosya'))).toBe(true);
  });
  await waitFor(() => {
    expect(sends).toEqual(['iki dosya', '']);
  });
  expect(has()).toBe(false);
  // Nothing of the field's left: the next text is a plain message.
  expect(sendFiles(FIELD, sending('düz metin'))).toBe(false);
});

test('sent while uploading: outgoing with its caption, queued when done; given up, the text comes back', async () => {
  let open: () => void = () => undefined;
  const { choose, sends } = field({ parts: new Promise((resolve) => (open = resolve)) });
  choose(text('yavaş.txt'));
  await screen.findByRole('progressbar');
  const first = sending('yavaş giden');
  act(() => {
    expect(sendFiles(FIELD, first)).toBe(true);
  });
  // The tray shows it going, with its caption; a plain message may go meanwhile.
  expect(screen.getByText(t('outgoing'))).toBeTruthy();
  expect(screen.getByText('“yavaş giden”')).toBeTruthy();
  expect(sendFiles(FIELD, sending('arada'))).toBe(false);

  // Given up before it was queued: the caption goes back to the field.
  act(() => {
    screen.getByRole('button', { name: t('removeFile', { name: 'yavaş.txt' }) }).click();
  });
  expect(first.backs()).toBe(1);
  expect(screen.queryByText(t('outgoing'))).toBeNull();

  // Another, left to finish: queued with its caption once the parts go, nothing comes back.
  choose(text('sonra.txt'));
  await screen.findByRole('progressbar');
  const second = sending('bekleyen');
  act(() => {
    expect(sendFiles(FIELD, second)).toBe(true);
  });
  open();
  await waitFor(() => {
    expect(sends).toEqual(['bekleyen']);
  });
  expect(second.backs()).toBe(0);
});

test('the server that cannot take files says why the upload waits; a lost connection does not', async () => {
  // The first part meets a lost connection, the second the server's "the file share is out of
  // reach" (503 unavailable); the third goes through. The client retries by itself all along.
  const answers: (() => Promise<Response>)[] = [
    () => Promise.reject(new TypeError('Failed to fetch')),
    () =>
      Promise.resolve(
        new Response(
          JSON.stringify({ title: 'x', status: 503, detail: 'x', code: 'unavailable' }),
          {
            status: 503,
          },
        ),
      ),
  ];
  let puts = 0;
  const { choose } = field({
    part: () => {
      puts += 1;
      return answers.shift()?.();
    },
  });
  choose(text('bekleyen.txt'));
  // The tray's own words (the sentence is also announced, in the live region outside it).
  const tray = within(screen.getByRole('region', { name: t('trayLabel') }));
  await waitFor(() => {
    expect(puts).toBe(1);
  });
  await tray.findByText(t('uploading', { percent: '0' }));
  expect(tray.queryByText(t('serverUnavailable'))).toBeNull();
  await tray.findByText(t('serverUnavailable'), undefined, { timeout: 5_000 });
  expect(puts).toBe(2);
  await tray.findByText(t('uploaded'), undefined, { timeout: 10_000 });
  expect(tray.queryByText(t('serverUnavailable'))).toBeNull();
}, 20_000);

test('a failed file of a draft set refuses the send, at that file; removed, the rest goes', async () => {
  // The two files upload side by side and either may end first: the good one's part waits until
  // the bad one has failed, then goes.
  let open: () => void = () => undefined;
  const { runtime, choose, sends } = field({ parts: new Promise((resolve) => (open = resolve)) });
  choose(text('iyi.txt'), text('kötü.txt'));
  await screen.findByText(t('failedRejected'));
  expect(
    screen.getByRole('progressbar', { name: t('progressLabel', { name: 'iyi.txt' }) }),
  ).toBeTruthy();
  open();
  await screen.findByText(t('waitingOthers'));
  expect(screen.getByRole('button', { name: t('retryFile', { name: 'kötü.txt' }) })).toBeTruthy();

  const refused = sending('bekle');
  act(() => {
    expect(sendFiles(FIELD, refused)).toBeNull();
  });
  expect(screen.getByText(t('sendBlocked'))).toBeTruthy();
  expect(sends).toEqual([]);
  expect(runtime.sender.sets()[0]?.held).toBe(true);

  act(() => {
    screen.getByRole('button', { name: t('removeFile', { name: 'kötü.txt' }) }).click();
  });
  // Removing the failed file sends nothing by itself and ends the refusal's words; the next send
  // takes the rest.
  expect(sends).toEqual([]);
  expect(screen.queryByText(t('sendBlocked'))).toBeNull();
  act(() => {
    expect(sendFiles(FIELD, sending('bekle'))).toBe(true);
  });
  await waitFor(() => {
    expect(sends).toEqual(['bekle']);
  });
  expect(refused.backs()).toBe(0);
});

test('a refusal is said only for a send that was tried; an outgoing set with a failed file waits', async () => {
  const { runtime, choose } = field();
  choose(text('kötü.txt'));
  await screen.findByText(t('failedRejected'));
  act(() => {
    expect(sendFiles(FIELD, sending('bekle'))).toBeNull();
  });
  act(() => {
    screen.getByRole('button', { name: t('removeFile', { name: 'kötü.txt' }) }).click();
  });
  // The field held nothing more; plain text went. A new file of the field fails: no send was
  // tried for it, so no refusal is said.
  expect(sendFiles(FIELD, sending('düz'))).toBe(false);
  choose(text('kötü.txt'));
  await screen.findByText(t('failedRejected'));
  expect(screen.queryByText(t('sendBlocked'))).toBeNull();
  act(() => {
    runtime.cancelSet(runtime.sender.sets()[0]?.id ?? '');
  });

  // Sent while being prepared, then its file fails: it does not say it will go by itself.
  act(() => {
    runtime.take([{ target: FIELD, files: [text('kötü.txt')], pasted: false }]);
    expect(sendFiles(FIELD, sending('gidecek mi'))).toBe(true);
  });
  await screen.findByText(t('failedRejected'));
  expect(screen.getByText(t('outgoingStopped'))).toBeTruthy();
  expect(screen.queryByText(t('outgoing'))).toBeNull();
});

test('the oldest selection carries the text, also while it is still being prepared', async () => {
  // The picture's header waits; the text file chosen after it is a draft set before it.
  let header: () => void = () => undefined;
  const read = new Promise<void>((resolve) => (header = resolve));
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
      naturalWidth = 0;
      naturalHeight = 0;
      removeAttribute(): void {
        // Nothing held.
      }
      set src(_url: string) {
        void read.then(() => this.onerror?.());
      }
    },
  );
  const { runtime, sends } = field();
  act(() => {
    runtime.take([
      {
        target: FIELD,
        files: [new File([new Uint8Array(10)], 'ekran.png', { type: 'image/png' })],
        pasted: false,
      },
    ]);
    runtime.take([{ target: FIELD, files: [text('not.txt')], pasted: false }]);
  });
  await screen.findByText(t('uploaded'));
  act(() => {
    expect(sendFiles(FIELD, sending('iki dosya'))).toBe(true);
  });
  header();
  await waitFor(() => {
    expect(sends).toHaveLength(2);
  });
  // The text file went at once without a caption; the picture, chosen first, with the text.
  expect(sends).toEqual(['', 'iki dosya']);
});

test('a text refused when its prepared selection becomes a set goes back; the files stay', async () => {
  const { runtime, sends } = field();
  const id = '0193a2b4-0000-7000-a000-000000000001';
  // Mentions the send's checks refuse by the time the set is made (here: one person twice).
  const refused = { ...sending('herkese'), mentions: { userIds: [id, id], everyone: false } };
  act(() => {
    runtime.take([{ target: FIELD, files: [text('dosya.txt')], pasted: false }]);
    expect(sendFiles(FIELD, refused)).toBe(true);
  });
  await screen.findByText(t('uploaded'));
  expect(refused.backs()).toBe(1);
  expect(runtime.sender.sets().map((set) => set.held)).toEqual([true]);
  expect(sends).toEqual([]);
});

test('an Enter while a selection is still being prepared applies to it', async () => {
  const { runtime, sends } = field();
  act(() => {
    runtime.take([{ target: FIELD, files: [text('hızlı.txt')], pasted: true }]);
    // Before its thumbnails are made (the next tick at the earliest).
    expect(sendFiles(FIELD, sending('yapıştırıp Enter'))).toBe(true);
  });
  await waitFor(() => {
    expect(sends).toEqual(['yapıştırıp Enter']);
  });
});

test('an Enter before the lazy part has taken the files is refused; they go with the next', async () => {
  vi.resetModules();
  // The first load alone: the lazy part has not connected in this module instance.
  const hand = await import('../../src/files/hand.ts');
  hand.handFiles(FIELD, [text('erken.txt')] as unknown as FileList, true);
  const early = sending('hemen');
  // Refused: the composer keeps the text in the field (and its draft); nothing is held here.
  expect(hand.sendFiles(FIELD, early)).toBeNull();
  expect(early.backs()).toBe(0);
  // A field without files: the text goes alone.
  expect(hand.sendFiles({ conversationId: 'başka' }, sending('x'))).toBe(false);
  // The part connects; without a running engine the files still wait, and the send is refused.
  const lazy = await import('../../src/files/runtime/runtime.ts');
  lazy.connectFiles(hand.filesBridge);
  expect(hand.sendFiles(FIELD, sending('hemen'))).toBeNull();
  expect(hand.filesWaiting()).toBe(true);
  // With the engine the part takes them: a draft of the field; the next Enter sends them with it.
  const { host, sends } = filesHost();
  hand.setFilesHost(host);
  try {
    lazy.drainHandoffs();
    expect(hand.filesWaiting()).toBe(false);
    const runtime = lazy.filesRuntime();
    await waitFor(() => {
      expect(runtime?.sender.sets().map((set) => set.held)).toEqual([true]);
    });
    expect(sends).toEqual([]);
    expect(hand.sendFiles(FIELD, sending('hemen'))).toBe(true);
    await waitFor(() => {
      expect(sends).toEqual(['hemen']);
    });
  } finally {
    await hand.stopFiles(false);
    hand.setFilesHost(null);
  }
});

test('the words of a size refusal name the limit this page knows', async () => {
  const format = createFormatters('tr');
  const known = formatSize(25 * 1_048_576, format);
  const { choose } = field({ maxFileBytes: 25 * 1_048_576 });
  // Over the ceiling: refused here, with the known limit when it is lower than the ceiling.
  const huge = text('dev.bin');
  Object.defineProperty(huge, 'size', { value: 200 * 1_048_576 });
  choose(huge);
  await screen.findByText(t('refusedTooLarge', { name: 'dev.bin', max: known }));
  // The server refuses a file over the known limit: larger than allowed, the known limit named.
  cleanup();
  await stopFiles(false);
  const small = field({ maxFileBytes: 5 });
  small.choose(text('sınır-büyük.txt', '0123456789'));
  await screen.findByText(t('failedTooLarge', { max: formatSize(5, format) }));
  // At or under it: both causes, and what to do.
  small.choose(text('sınır-küçük.txt', '012'));
  await screen.findByText(t('failedTooManyUnsent'));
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
  const { requests } = field({ kv });
  await screen.findByText(t('interrupted', { names: 'rapor.pdf' }));
  expect(requests).toContain('DELETE /api/v1/uploads/0193a2b4-0000-7000-b000-000000000001');
  expect(kv.has(UPLOADS_KEY)).toBe(false);
});

test("the viewer steps through the conversation's pictures, asked as the store answers", async () => {
  const chat = new timeline.FakeChat();
  const store = new MemoryStorage();
  const pictures = [1, 2, 3].map((n) =>
    timeline.message(n, {
      kind: 2,
      body: '',
      attachments: [attachment({ id: `f${String(n)}`, name: `foto${String(n)}.jpg`, state: 1 })],
    }),
  );
  await store.write({ putMessages: pictures });
  Object.assign(chat.client, {
    messageViews: async (id: string, query: MessageQuery) =>
      (await store.listMessages(id, query)).map((m) => chat.viewOf(m)),
  });
  render(
    <PictureViewer
      conversationId={CONVERSATION}
      attachmentId="f2"
      attachments={pictures[1]?.attachments ?? []}
      seq={2n}
      onClose={() => undefined}
    />,
    { wrapper: timeline.providers(chat) },
  );
  const t = createTranslator(viewMessages, 'tr');
  await screen.findByText(t('viewerPosition', { index: 2, count: 3 }));
  await userEvent.keyboard('{ArrowRight}');
  expect(screen.getByRole('dialog', { name: 'foto3.jpg' })).toBeDefined();
  expect(screen.getByRole<HTMLButtonElement>('button', { name: t('viewerNext') }).disabled).toBe(
    true,
  );
  await userEvent.keyboard('{ArrowRight}{ArrowLeft}{ArrowLeft}');
  expect(screen.getByRole('dialog', { name: 'foto1.jpg' })).toBeDefined();
});
