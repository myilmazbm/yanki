// M4 files on the client (docs/m4-plan.md T12, exit line 2; docs/protocol.md "M4: dosyalar"): the
// upload module against the reference server behind the fake chat server, with network cuts; the
// file message through the queue; the newer-store path. Where a regression would hide only.
import { createHash } from 'node:crypto';
import type { FakeChatServer, FakeClock, FakeUploadRequest } from '@yanki/test-utils';
import { createFakeClock, flush, startFakeChatServer } from '@yanki/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { createChatClient, MemoryStorage, StorageNewerError } from '../src/index.js';
import type { ChatClient, MessageView, OutboxEntry } from '../src/index.js';
import {
  createFileSender,
  createUploadApi,
  Transfer,
  TransferError,
  UPLOADS_KEY,
  webCryptoSha256,
} from '../src/uploads/index.js';
import type { FileSender, UploadSource } from '../src/uploads/index.js';
import { seededRandom } from './helpers.js';

const PART = 8 * 1024 * 1024;

/** Deterministic bytes of `size`. */
function bytesOf(size: number, seed = 1): Uint8Array<ArrayBuffer> {
  const bytes = new Uint8Array(size);
  let x = seed;
  for (let i = 0; i < size; i += 1) {
    x = (x * 1_103_515_245 + 12_345) >>> 0;
    bytes[i] = x >>> 24;
  }
  return bytes;
}

function sourceOf(bytes: Uint8Array<ArrayBuffer>): UploadSource {
  return {
    size: bytes.length,
    read: (start, end) => Promise.resolve(bytes.slice(start, end)),
  };
}

interface World {
  clock: FakeClock;
  server: FakeChatServer;
  me: string;
  peer: string;
  conversationId: string;
  storage: MemoryStorage;
  chat: ChatClient;
  sender: FileSender;
  settle(): Promise<void>;
}

const worlds: World[] = [];
afterEach(async () => {
  for (const world of worlds.splice(0)) {
    await world.sender.dispose();
    world.chat.stop();
  }
});

async function world(
  options: {
    level?: number;
    serverLevel?: number;
    /** Frames the client never sees (a lost event); `true` drops it. */
    dropFrame?: (data: string) => boolean;
  } = {},
): Promise<World> {
  const clock = createFakeClock();
  const server = startFakeChatServer({
    now: () => clock.now(),
    ...(options.serverLevel === undefined ? {} : { featureLevel: options.serverLevel }),
  });
  const me = server.addUser('alice');
  const peer = server.addUser('bob');
  const created = server.httpOk(me, 'POST', '/api/v1/conversations/dm', { userId: peer });
  const conversationId = (created.conversation as { id: string }).id;
  const storage = new MemoryStorage();
  const timers = {
    setTimeout: (handler: () => void, ms: number) => clock.setTimeout(handler, ms),
    clearTimeout: (handle: unknown) => {
      clock.clearTimeout(handle);
    },
    now: () => clock.now(),
  };
  const chat = createChatClient({
    endpoints: ['ws://n1.corp.example/ws'],
    baseUrl: 'https://yanki.corp.example',
    fetch: server.fetch,
    getToken: () => Promise.resolve(server.token(me)),
    deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
    userId: me,
    client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
    storage,
    webSocketFactory: (url, protocols) => {
      const socket = server.webSocketFactory(url, protocols);
      const drop = options.dropFrame;
      if (drop === undefined) return socket;
      let handler: typeof socket.onmessage = null;
      Object.defineProperty(socket, 'onmessage', {
        get: () => handler,
        set: (next: typeof socket.onmessage) => {
          handler =
            next === null
              ? null
              : (event) => {
                  if (!drop(String(event.data))) next(event);
                };
        },
      });
      return socket;
    },
    timers,
    random: seededRandom(7),
    supportedFeatureLevel: options.level ?? 4,
  });
  const sender = createFileSender(chat, {
    baseUrl: 'https://yanki.corp.example',
    fetch: server.uploadFetch,
    getToken: () => Promise.resolve(server.token(me)),
    kv: storage.kv,
    timers,
    random: seededRandom(8),
  });
  const w: World = {
    clock,
    server,
    me,
    peer,
    conversationId,
    storage,
    chat,
    sender,
    async settle() {
      for (let i = 0; i < 20; i += 1) {
        await flush();
        await clock.advanceAsync(50);
      }
    },
  };
  worlds.push(w);
  await chat.start();
  for (let i = 0; i < 100 && chat.ws.state !== 'open'; i += 1) await clock.advanceAsync(100);
  await w.settle();
  return w;
}

/**
 * Advance virtual time until `done` holds (the back-off waits are virtual; hashing and reading the
 * source take real time, so each round also yields to the event loop for a moment).
 */
async function until(w: World, done: () => boolean, what: string, stepMs = 250): Promise<void> {
  for (let i = 0; i < 2_000 && !done(); i += 1) {
    await new Promise((resolve) => setTimeout(resolve, 2));
    await flush();
    await w.clock.advanceAsync(stepMs);
  }
  if (!done()) throw new Error(`timed out: ${what}`);
}

async function ownFileMessage(w: World): Promise<MessageView | undefined> {
  const views = await w.chat.messageViews(w.conversationId, { limit: 10 });
  return views.find((v) => v.attachments !== undefined);
}

describe('upload: resume after a network cut (exit line 2)', () => {
  const size = 2 * PART + 1_000; // three parts
  const places: [string, (r: FakeUploadRequest) => 'before' | 'after' | undefined][] = [
    // Inside part 2: the body was on its way, nothing was recorded.
    ['inside a part', (r) => (r.path.endsWith('/parts/2') ? 'before' : undefined)],
    // Part 1 was recorded but its answer was lost: the cut fell between two parts.
    ['between parts', (r) => (r.path.endsWith('/parts/1') ? 'after' : undefined)],
    // The completion was applied and its answer lost.
    ['at complete', (r) => (r.path.endsWith('/complete') ? 'after' : undefined)],
  ];
  for (const [place, rule] of places) {
    it(`sends no recorded part twice when the cut falls ${place}`, async () => {
      const w = await world();
      const content = bytesOf(size);
      let cuts = 0;
      w.server.cutUpload = (request) => {
        if (cuts > 0) return undefined;
        const cut = rule(request);
        if (cut !== undefined) cuts += 1;
        return cut;
      };
      w.sender.select(w.conversationId, [{ source: sourceOf(content), name: 'rapor.pdf' }]);
      await until(w, () => w.sender.sets().length === 0, 'the set is queued');
      await until(w, () => w.chat.outbox.list().length === 0, 'acked');
      expect(cuts).toBe(1);

      const parts = w.server.uploads.filter((r) => r.method === 'PUT');
      const recorded = parts.filter((r) => r.status === 204 && r.cut === undefined);
      // Every part the server recorded went once; the cut one at most twice.
      const paths = recorded.map((r) => r.path);
      expect(new Set(paths).size).toBe(paths.length);
      const sent = parts.reduce((n, r) => n + r.bytes, 0);
      expect(sent).toBeLessThanOrEqual(size + 2 * PART);

      // One message, its file whole on the server.
      const file = (await ownFileMessage(w))?.attachments?.[0];
      expect(file?.size).toBe(size);
      w.server.reference.scanSettle('clean');
      const download = w.server.reference.request(w.server.token(w.me), {
        method: 'GET',
        path: `/api/v1/conversations/${w.conversationId}/attachments/${file?.id ?? ''}`,
      });
      expect(download.status).toBe(200);
      const digest = (b: Uint8Array): string => createHash('sha256').update(b).digest('hex');
      expect(digest(download.bytes ?? new Uint8Array())).toBe(digest(content));
    });
  }

  const isState = (r: FakeUploadRequest): boolean => r.method === 'GET';
  const isPart = (r: FakeUploadRequest): boolean => r.method === 'PUT';

  it('sends no part while the server says it cannot take files, and the part once when it can', async () => {
    const w = await world();
    const gets: number[] = [];
    let down = false;
    w.server.cutUpload = (request) => {
      // The share goes down at the first part and comes back after the 25th state read.
      if (isPart(request) && !down && gets.length === 0) down = true;
      if (isState(request)) gets.push(w.clock.now());
      if (gets.length > 25) down = false;
      w.server.reference.shareUnavailable = down;
      return undefined;
    };
    const file = (): ReturnType<FileSender['sets']>[number]['files'][number] | undefined =>
      w.sender.sets()[0]?.files[0];
    w.sender.select(w.conversationId, [{ source: sourceOf(bytesOf(10)), name: 'a.txt' }]);
    await until(
      w,
      () => gets.length >= 20 || file()?.state === 'failed',
      'twenty state reads',
      1_000,
    );
    expect(file()?.state).toBe('uploading');
    expect(file()?.serverUnavailable).toBe(true);
    // The part's body went once (its 503); since then only the question.
    expect(w.server.uploads.filter(isPart)).toHaveLength(1);
    const gaps = gets.slice(1).map((at, i) => at - (gets[i] ?? 0));
    // Backing off up to the cap (30 s ±20 %), never beyond it.
    expect(gets[0]).toBeDefined();
    for (const gap of gaps.slice(6)) {
      expect(gap).toBeGreaterThanOrEqual(24_000);
      expect(gap).toBeLessThanOrEqual(36_500);
    }

    await until(
      w,
      () => w.sender.sets().length === 0,
      'the set is queued once the share is back',
      1_000,
    );
    // Exactly once more, on the first "yes".
    const parts = w.server.uploads.filter(isPart);
    expect(parts.map((r) => r.status)).toEqual([503, 204]);
    expect(gets).toHaveLength(26);
  });

  it('still stops after its attempts when the connection is lost', async () => {
    const w = await world();
    let puts = 0;
    w.server.cutUpload = (request) => {
      if (request.method !== 'PUT') return undefined;
      puts += 1;
      return 'before';
    };
    w.sender.select(w.conversationId, [{ source: sourceOf(bytesOf(10)), name: 'a.txt' }]);
    await until(w, () => w.sender.sets()[0]?.files[0]?.state === 'failed', 'the file fails');
    expect(w.sender.sets()[0]?.files[0]?.failure).toBe('network');
    expect(puts).toBe(10);
  });

  it('does not end a wait on the share for lost connections spread over it', async () => {
    const w = await world();
    let gets = 0;
    w.server.cutUpload = (request) => {
      if (isPart(request) && gets === 0) w.server.reference.shareUnavailable = true;
      if (!isState(request)) return undefined;
      gets += 1;
      // Forty questions: every third one is lost (more losses than the attempts), the rest say "wait".
      w.server.reference.shareUnavailable = gets <= 40;
      return gets <= 40 && gets % 3 === 0 ? 'before' : undefined;
    };
    w.sender.select(w.conversationId, [{ source: sourceOf(bytesOf(10)), name: 'a.txt' }]);
    await until(
      w,
      () => w.sender.sets().length === 0 || w.sender.sets()[0]?.files[0]?.state === 'failed',
      'the set is queued once the share is back',
      5_000,
    );
    expect(w.sender.sets()).toHaveLength(0);
    expect(gets).toBe(41);
    expect(w.server.uploads.filter(isPart)).toHaveLength(2);
  });

  it('does not send the part on every interval when "yes" is followed by 503 again', async () => {
    const w = await world();
    // A node that says "yes" while the parts still get 503 (two nodes that disagree, or an older
    // server that never writes the flag), for sixty questions.
    let gets = 0;
    w.server.cutUpload = (request) => {
      if (isState(request)) gets += 1;
      w.server.reference.shareUnavailable = isPart(request) && gets < 60;
      return undefined;
    };
    w.sender.select(w.conversationId, [{ source: sourceOf(bytesOf(10)), name: 'a.txt' }]);
    await until(w, () => w.sender.sets().length === 0, 'the set is queued at last', 5_000);
    // The questions between two sends of the part: 1, then doubling after each "yes" proved
    // false, at most 16; the part went through on the first send after the sixtieth question.
    const between: number[] = [];
    let run = 0;
    for (const r of w.server.uploads) {
      if (isState(r)) run += 1;
      if (isPart(r)) {
        between.push(run);
        run = 0;
      }
    }
    expect(between).toEqual([0, 1, 2, 4, 8, 16, 16, 16]);
    expect(w.server.uploads.filter(isPart).at(-1)?.status).toBe(204);
  });

  /** The state reads before each request that `is` picks. */
  const questionsBefore = (w: World, is: (r: FakeUploadRequest) => boolean): number[] => {
    const between: number[] = [];
    let run = 0;
    for (const r of w.server.uploads) {
      if (isState(r)) run += 1;
      if (is(r)) {
        between.push(run);
        run = 0;
      }
    }
    return between;
  };

  it('sends the part on the first "yes" after a long outage, flaps or not', async () => {
    const w = await world();
    // Two flaps at the start (the first three sends get 503), then twenty "no" answers, then "yes".
    let gets = 0;
    let puts = 0;
    w.server.cutUpload = (request) => {
      if (isState(request)) gets += 1;
      if (isPart(request)) puts += 1;
      w.server.reference.shareUnavailable = isPart(request) ? puts <= 3 : gets > 3 && gets < 24;
      return undefined;
    };
    w.sender.select(w.conversationId, [{ source: sourceOf(bytesOf(10)), name: 'a.txt' }]);
    await until(w, () => w.sender.sets().length === 0, 'the set is queued', 5_000);
    // Four questions were due after the second flap; they were asked during the outage, so the
    // twenty-fourth question, the first "yes", let the part go.
    expect(questionsBefore(w, isPart)).toEqual([0, 1, 2, 21]);
    expect(w.server.uploads.filter(isPart).map((r) => r.status)).toEqual([503, 503, 503, 204]);
  });

  it('asks the completion again on the first "yes", without doubling', async () => {
    const w = await world();
    // The completion gets 503 unavailable five times while the state says "yes" (a busy object).
    const isComplete = (r: FakeUploadRequest): boolean => r.path.endsWith('/complete');
    let completes = 0;
    w.server.cutUpload = (request) => {
      if (isComplete(request)) completes += 1;
      w.server.reference.shareUnavailable = isComplete(request) && completes <= 5;
      return undefined;
    };
    w.sender.select(w.conversationId, [{ source: sourceOf(bytesOf(10)), name: 'a.txt' }]);
    await until(w, () => w.sender.sets().length === 0, 'the set is queued', 5_000);
    expect(questionsBefore(w, isComplete)).toEqual([0, 1, 1, 1, 1, 1]);
  });

  it("gives a picture's thumbnail up within its attempts while the share is down", async () => {
    const w = await world();
    // The opens go through; every part (the file's 10 bytes, the thumbnail's 20) answers 503.
    w.server.cutUpload = (request) => {
      if (isPart(request)) w.server.reference.shareUnavailable = true;
      return undefined;
    };
    w.sender.select(w.conversationId, [
      {
        source: sourceOf(bytesOf(10)),
        name: 'foto.png',
        mediaType: 'image/png',
        thumbnail: { source: sourceOf(bytesOf(20, 3)), mediaType: 'image/png' },
      },
    ]);
    const parts = (bytes: number): number =>
      w.server.uploads.filter((r) => isPart(r) && r.bytes === bytes).length;
    await until(
      w,
      () => w.server.uploads.filter(isState).length >= 20,
      'the file waits through twenty questions',
      1_000,
    );
    expect(w.sender.sets()[0]?.files[0]?.state).toBe('uploading');
    // Each body once; the thumbnail asked within its attempts and was given up (its session cancelled).
    expect(parts(10)).toBe(1);
    expect(parts(20)).toBe(1);
    expect(w.server.uploads.filter((r) => r.method === 'DELETE')).toHaveLength(1);
  });

  function transferOf(
    w: World,
    signal?: AbortSignal,
    onWait?: (waiting: boolean) => void,
  ): Transfer {
    const api = createUploadApi({
      baseUrl: 'https://yanki.corp.example',
      fetch: w.server.uploadFetch,
      getToken: () => Promise.resolve(w.server.token(w.me)),
    });
    return new Transfer(
      {
        api,
        timers: {
          setTimeout: (handler: () => void, ms: number) => w.clock.setTimeout(handler, ms),
          clearTimeout: (handle: unknown) => {
            w.clock.clearTimeout(handle);
          },
          now: () => w.clock.now(),
        },
        random: seededRandom(9),
        sha256: webCryptoSha256,
        ...(signal === undefined ? {} : { signal }),
        maxFileBytes: PART,
        ...(onWait === undefined ? {} : { onServerUnavailable: onWait }),
      },
      sourceOf(bytesOf(10)),
    );
  }

  it('ends a wait on the share at once when the file is cancelled', async () => {
    const w = await world();
    w.server.cutUpload = (request) => {
      if (isPart(request)) w.server.reference.shareUnavailable = true;
      return undefined;
    };
    const controller = new AbortController();
    let waiting = false;
    let ended: unknown;
    transferOf(w, controller.signal, (unavailable) => {
      waiting = unavailable;
    })
      .run({ conversationId: w.conversationId, name: 'a.txt', mediaType: 'text/plain', size: 10 })
      .catch((error: unknown) => {
        ended = error;
      });
    // Into the waits at the cap, after the part's 503.
    await until(w, () => w.server.uploads.filter(isState).length >= 8, 'eight questions', 1_000);
    expect(waiting).toBe(true);
    // No virtual time passes: only the abort can end the wait.
    controller.abort();
    for (let i = 0; i < 5; i += 1) await flush();
    expect(ended).toBeInstanceOf(TransferError);
    expect((ended as TransferError).reason).toBe('aborted');
  });

  it('sends no part at a resume whose state says the server cannot take files', async () => {
    const w = await world();
    const api = createUploadApi({
      baseUrl: 'https://yanki.corp.example',
      fetch: w.server.uploadFetch,
      getToken: () => Promise.resolve(w.server.token(w.me)),
    });
    const request = {
      conversationId: w.conversationId,
      name: 'a.txt',
      mediaType: 'text/plain',
      size: 10,
    };
    const opened = await api.open(request);
    w.server.reference.shareUnavailable = true;
    let done = false;
    void transferOf(w)
      .run(request, opened.id)
      .then(() => {
        done = true;
      });
    await until(w, () => w.server.uploads.filter(isState).length >= 10, 'ten questions', 1_000);
    expect(w.server.uploads.filter(isPart)).toHaveLength(0);
    w.server.reference.shareUnavailable = false;
    await until(w, () => done, 'the upload completes', 1_000);
    expect(w.server.uploads.filter(isPart).map((r) => r.status)).toEqual([204]);
  });

  it('waits for the share from about 1 s, doubling to the 30 s cap, and from the short wait again after progress', async () => {
    // docs/protocol.md "Pay beklerken" (the lead's decision of 2026-12-09, m4-lab2-findings): the question costs neither
    // side a part's bytes, so the wait starts short and doubles to the cap (each with its ±20 % spread), for the open
    // refused with 503 as for the state reads after a part's 503; progress starts it short again.
    const w = await world();
    const opens: number[] = [];
    const gets: number[] = [];
    let back = false;
    let downAgain = false;
    w.server.reference.shareUnavailable = true;
    w.server.cutUpload = (request) => {
      if (request.method === 'POST' && request.path.endsWith('/uploads')) opens.push(w.clock.now());
      if (isState(request)) gets.push(w.clock.now());
      if (back && isPart(request) && !downAgain) {
        // The part meets the share gone again, after the open went through (progress).
        downAgain = true;
        w.server.reference.shareUnavailable = true;
      }
      return undefined;
    };
    const gapsWithin = (times: number[], seconds: number[]): void => {
      seconds.forEach((s, i) => {
        const gap = (times[i + 1] ?? Number.NaN) - (times[i] ?? Number.NaN);
        expect(gap).toBeGreaterThanOrEqual(s * 1_000 * 0.8 - 300);
        expect(gap).toBeLessThanOrEqual(s * 1_000 * 1.2 + 300);
      });
    };
    let done = false;
    void transferOf(w)
      .run({ conversationId: w.conversationId, name: 'a.txt', mediaType: 'text/plain', size: 10 })
      .then(() => {
        done = true;
      });

    await until(w, () => opens.length >= 8, 'eight opens', 250);
    gapsWithin(opens, [1, 2, 4, 8, 16, 30, 30]);

    back = true;
    w.server.reference.shareUnavailable = false;
    await until(w, () => gets.length >= 6, 'six questions after the part', 250);
    expect(w.server.uploads.filter(isPart).map((r) => r.status)).toEqual([503]);
    gapsWithin(gets, [2, 4, 8, 16, 30]);

    w.server.reference.shareUnavailable = false;
    await until(w, () => done, 'the upload completes', 1_000);
    expect(w.server.uploads.filter(isPart).map((r) => r.status)).toEqual([503, 204]);
  });
});

describe('one selection is one message (T12)', () => {
  it('keeps the set with a failed file, and sends the rest once that file is removed', async () => {
    const w = await world();
    const queued: string[] = [];
    w.sender.on('queued', (id) => queued.push(id));
    const setId = w.sender.select(
      w.conversationId,
      [
        { source: sourceOf(bytesOf(10)), name: 'ok.txt', mediaType: 'text/plain; charset=utf-8' },
        { source: sourceOf(bytesOf(10, 2)), name: 'setup.EXE' },
      ],
      'iki dosya',
    );
    // The two uploads run independently: the refused one ends after its open, the good one after
    // its read, its digest (Web Crypto, real time on the thread pool) and its part, in either
    // order. Wait until neither is still on its way (or the set is gone, which the next line
    // then reports): `settle()` only turns the event loop and the virtual clock, it does not
    // wait for the digest.
    await until(
      w,
      () => w.sender.sets()[0]?.files.every((f) => f.state !== 'uploading') ?? true,
      'both uploads end',
    );
    await w.settle();
    const [set] = w.sender.sets();
    expect(set?.files.map((f) => [f.name, f.state, f.failure])).toEqual([
      ['ok.txt', 'done', undefined],
      ['setup.EXE', 'failed', 'blocked'],
    ]);
    // Nothing was queued while a file of the set is failed (the good file has completed, so a
    // queue that ignored the failed one would have sent by now); the work still counts as pending.
    expect(queued).toEqual([]);
    expect(w.chat.outbox.list()).toEqual([]);
    expect(w.chat.hasPendingOperations()).toBe(true);

    w.sender.cancelFile(setId, '1');
    await until(w, () => w.sender.sets().length === 0, 'the set is queued');
    await until(w, () => w.chat.outbox.list().length === 0, 'acked');
    const view = await ownFileMessage(w);
    expect(view?.displayBody).toBe('iki dosya');
    expect(view?.attachments?.map((a) => [a.name, a.mediaType])).toEqual([
      ['ok.txt', 'text/plain'],
    ]);
    expect(w.chat.hasPendingOperations()).toBe(false);
  });

  it('cancels a file together with its thumbnail', async () => {
    const w = await world();
    const setId = w.sender.select(w.conversationId, [
      {
        source: sourceOf(bytesOf(10)),
        name: 'foto.png',
        mediaType: 'image/png',
        thumbnail: { source: sourceOf(bytesOf(20, 3)), mediaType: 'image/png' },
      },
      { source: sourceOf(bytesOf(10, 2)), name: 'setup.EXE' },
    ]);
    const completes = (): number =>
      w.server.uploads.filter((r) => r.path.endsWith('/complete') && r.status === 200).length;
    await until(w, () => completes() === 2, 'the file and its thumbnail complete');
    await until(
      w,
      () => w.sender.sets()[0]?.files.some((f) => f.state === 'failed') === true,
      'the blocked file fails',
    );
    w.sender.cancelSet(setId);
    await w.settle();
    // The file first, then its thumbnail; the file's cancel already took the thumbnail with it (the
    // server's store and the reference server cancel a file's thumbnails with it), so the second
    // answer is 404, which the sender ignores.
    const deletes = w.server.uploads.filter((r) => r.method === 'DELETE');
    expect(deletes.map((r) => r.status)).toEqual([204, 404]);
  });

  it('keeps a set whose message was not queued, with its caption and mentions', async () => {
    const w = await world();
    const send = w.chat.send.bind(w.chat);
    w.chat.send = () => Promise.reject(new Error('storage failed'));
    const refused: string[] = [];
    w.sender.on('notQueued', (_set, reason) => refused.push(reason));
    const setId = w.sender.select(
      w.conversationId,
      [{ source: sourceOf(bytesOf(10)), name: 'a.txt' }],
      'bak',
      { mentions: { userIds: [w.peer.toUpperCase()], everyone: false } },
    );
    await until(w, () => refused.length > 0, 'not queued');
    expect(refused).toEqual(['storage']);
    expect(w.sender.sets()[0]?.notQueued).toBe('storage');
    expect(w.chat.hasPendingOperations()).toBe(true);
    expect(() => {
      w.sender.setCaption(setId, 'x'.repeat(4_001));
    }).toThrow(/caption-too-long/);

    w.chat.send = send;
    w.sender.retrySet(setId);
    await until(w, () => w.sender.sets().length === 0, 'queued');
    await until(w, () => w.chat.outbox.list().length === 0, 'acked');
    const view = await ownFileMessage(w);
    expect(view?.displayBody).toBe('bak');
    expect(view?.stored?.mentions?.userIds).toEqual([w.peer]);
  });

  it('after a reload, leaves alone the files a queued send holds', async () => {
    const w = await world({ serverLevel: 3 });
    const held = '0190f0a1-0000-7000-8000-0000000000f1';
    await w.chat.send(w.conversationId, '', '', {
      attachments: [{ id: held, name: 'a.txt', mediaType: 'text/plain', size: 4 }],
    });
    await w.storage.kv.set(
      UPLOADS_KEY,
      JSON.stringify([
        {
          c: w.conversationId,
          f: [
            { n: 'a.txt', u: held },
            { n: 'b.txt', u: '0190f0a1-0000-7000-8000-0000000000f2' },
          ],
        },
      ]),
    );
    const next = createFileSender(w.chat, {
      baseUrl: 'https://yanki.corp.example',
      fetch: w.server.uploadFetch,
      kv: w.storage.kv,
    });
    expect(await next.interrupted()).toEqual([
      { conversationId: w.conversationId, names: ['b.txt'] },
    ]);
    // Below level 4 no upload route is called, a cancel included.
    expect(w.server.uploads).toEqual([]);
    await next.dispose();
  });

  it('holds a set until it is sent, before or after its uploads complete', async () => {
    const w = await world();
    const queued: string[] = [];
    w.sender.on('queued', (setId) => queued.push(setId));
    const file = (seed: number) => ({ source: sourceOf(bytesOf(10, seed)), name: 'a.txt' });
    const done = w.sender.select(w.conversationId, [file(1)], '', {}, { hold: true });
    await until(w, () => w.sender.sets()[0]?.files[0]?.state === 'done', 'the held file completes');
    await w.settle();
    // Completed, not queued: a draft that still counts as pending work.
    expect(w.sender.sets().map((set) => set.held)).toEqual([true]);
    expect(queued).toEqual([]);
    expect(w.chat.outbox.list()).toEqual([]);
    expect(w.chat.hasPendingOperations()).toBe(true);

    // A caption over the limit changes nothing.
    expect(() => {
      w.sender.send(done, 'x'.repeat(4_001));
    }).toThrow(/caption-too-long/);
    await w.settle();
    expect(w.sender.sets()[0]?.held).toBe(true);
    expect(w.sender.sets()[0]?.caption).toBe('');
    expect(queued).toEqual([]);
    // Refused mentions change nothing either.
    expect(() => {
      w.sender.send(done, 'iki kez', { mentions: { userIds: [w.peer, w.peer], everyone: false } });
    }).toThrow(expect.objectContaining({ reason: 'invalid-mention' }));
    await w.settle();
    expect(w.sender.sets()[0]?.held).toBe(true);
    expect(w.sender.sets()[0]?.caption).toBe('');
    expect(queued).toEqual([]);

    // Sent after completing: queued at once, with its caption.
    w.sender.send(done, 'sonra yazdım');
    await until(w, () => queued.length === 1, 'queued');
    await until(w, () => w.chat.outbox.list().length === 0, 'acked');
    expect((await ownFileMessage(w))?.displayBody).toBe('sonra yazdım');

    // Sent before completing: no longer held, queued when its upload completes.
    let lets: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => (lets = resolve));
    const slow = w.sender.select(
      w.conversationId,
      [
        {
          source: { size: 10, read: (s, e) => gate.then(() => bytesOf(10, 2).slice(s, e)) },
          name: 'b.txt',
        },
      ],
      '',
      {},
      { hold: true },
    );
    w.sender.send(slow, 'önce yazdım');
    expect(w.sender.sets()[0]?.held).toBeUndefined();
    expect(queued).toHaveLength(1);
    // A set that is not held is left alone by a second send.
    w.sender.send(slow, 'ikinci kez');
    expect(w.sender.sets()[0]?.caption).toBe('önce yazdım');
    expect(queued).toHaveLength(1);
    lets();
    await until(w, () => queued.length === 2, 'queued when done');
    await until(w, () => w.chat.outbox.list().length === 0, 'acked');
    const views = await w.chat.messageViews(w.conversationId, { limit: 10 });
    expect(views.filter((v) => v.attachments !== undefined).map((v) => v.displayBody)).toEqual([
      'sonra yazdım',
      'önce yazdım',
    ]);
    expect(w.chat.hasPendingOperations()).toBe(false);

    // A held set whose unfinished file is removed, leaving only completed ones, stays held.
    const never = new Promise<Uint8Array<ArrayBuffer>>(() => undefined);
    const pair = w.sender.select(
      w.conversationId,
      [file(3), { source: { size: 10, read: () => never }, name: 'c.txt' }],
      '',
      {},
      { hold: true },
    );
    await until(w, () => w.sender.sets()[0]?.files[0]?.state === 'done', 'the first completes');
    w.sender.cancelFile(pair, '1');
    await w.settle();
    expect(w.sender.sets().map((set) => [set.held, set.files.length])).toEqual([[true, 1]]);
    expect(queued).toHaveLength(2);
    expect(w.chat.outbox.list()).toEqual([]);
  });

  it('opens a file over the announced limit and follows the answer; refuses one over the ceiling', async () => {
    const w = await world();
    const sized = (size: number) => ({
      source: { size, read: (s: number, e: number) => Promise.resolve(new Uint8Array(e - s)) },
      name: 'büyük.bin',
    });
    // Over M4's ceiling: refused before anything is opened.
    expect(() => w.sender.select(w.conversationId, [sized(134_217_729)])).toThrow(/file-too-large/);
    expect(w.server.uploads).toEqual([]);
    // Over the announced 100 MiB, under the ceiling: the open goes (no file byte), the node's
    // answer decides; this one still refuses it, named against the announced limit.
    w.sender.select(w.conversationId, [sized(110 * 1024 * 1024)]);
    await until(w, () => w.sender.sets()[0]?.files[0]?.state === 'failed', 'refused');
    expect(w.sender.sets()[0]?.files[0]?.failure).toBe('too-large');
    expect(w.server.uploads.map((r) => [r.method, r.status])).toEqual([['POST', 422]]);
  });

  it('refuses what the contract refuses before anything is opened', async () => {
    const w = await world();
    const file = { source: sourceOf(bytesOf(4)), name: 'a.png' };
    expect(() => w.sender.select(w.conversationId, Array(11).fill(file))).toThrow(/too-many-files/);
    expect(() => w.sender.select(w.conversationId, [{ ...file, width: 10 }])).toThrow(
      /invalid-dimensions/,
    );
    expect(() =>
      w.sender.select(w.conversationId, [{ ...file, placeholder: 'not blurhash!' }]),
    ).toThrow(/invalid-placeholder/);
    expect(() =>
      w.sender.select(w.conversationId, [
        { ...file, thumbnail: { source: sourceOf(bytesOf(300_000)), mediaType: 'image/png' } },
      ]),
    ).toThrow(/invalid-thumbnail/);
    expect(w.server.uploads).toEqual([]);
  });
});

describe('the file message', () => {
  it('keeps the sender row shape across the Ack, and takes a verdict that arrives after the send', async () => {
    const w = await world();
    w.sender.select(w.conversationId, [
      {
        source: sourceOf(bytesOf(100)),
        name: 'foto.png',
        mediaType: 'image/png',
        width: 4,
        height: 3,
      },
    ]);
    let pending: OutboxEntry | undefined;
    w.sender.on('queued', (_set, clientMsgId) => {
      pending = w.chat.outbox.list().find((e) => e.clientMsgId === clientMsgId);
    });
    await until(w, () => pending !== undefined, 'queued');
    const before = pending?.attachments;
    await until(w, () => w.chat.outbox.list().length === 0, 'acked');
    const sent = await ownFileMessage(w);
    expect(sent?.stored?.kind).toBe(2);
    expect(sent?.attachments).toEqual(before);
    expect(sent?.attachments?.[0]?.state).toBeUndefined(); // scanning

    w.server.reference.scanSettle('harmful');
    w.server.pump();
    await w.settle();
    const after = await ownFileMessage(w);
    expect(after?.attachments?.[0]?.state).toBe(2);
    expect(after?.stored?.rev).toBeGreaterThan(0n);
  });

  it('takes the exact rev-0 state when the own event is lost after the Ack', async () => {
    let dropping = false;
    let dropped = 0;
    const w = await world({
      dropFrame: (data) => {
        if (!dropping || !data.includes('"messageAppended"')) return false;
        dropping = false;
        dropped += 1;
        return true;
      },
    });
    // An upload completed and scanned clean before the send: rev 0 carries CLEAN, no change follows.
    const token = w.server.token(w.me);
    const content = bytesOf(4);
    const opened = w.server.reference.request(token, {
      method: 'POST',
      path: '/api/v1/uploads',
      json: { conversationId: w.conversationId, name: 'a.txt', mediaType: 'text/plain', size: '4' },
    }).json as { upload: { id: string } };
    const id = opened.upload.id;
    const digest = createHash('sha256').update(content).digest('base64');
    w.server.reference.request(token, {
      method: 'PUT',
      path: `/api/v1/uploads/${id}/parts/1`,
      headers: { 'content-digest': `sha-256=:${digest}:` },
      body: content,
    });
    w.server.reference.request(token, { method: 'POST', path: `/api/v1/uploads/${id}/complete` });
    w.server.reference.scanSettle('clean');

    dropping = true;
    await w.chat.send(w.conversationId, '', '', {
      attachments: [{ id, name: 'a.txt', mediaType: 'text/plain', size: 4 }], // scanning
    });
    await until(w, () => w.chat.outbox.list().length === 0, 'acked');
    expect(dropped).toBe(1);
    let state: number | undefined;
    await until(
      w,
      () => {
        void ownFileMessage(w).then((v) => (state = v?.attachments?.[0]?.state));
        return state === 1;
      },
      'the exact state arrives',
    );
  });

  it('never puts an M4 field on a connection below level 4', async () => {
    const w = await world({ serverLevel: 3 });
    expect(() =>
      w.sender.select(w.conversationId, [{ source: sourceOf(bytesOf(4)), name: 'a.txt' }]),
    ).toThrow(/feature-level/);
    // A queued file message (made while a level-4 node was reachable) waits for one.
    const attachment = {
      id: '0190f0a1-0000-7000-8000-0000000000f1',
      name: 'a.txt',
      mediaType: 'text/plain',
      size: 4,
    };
    await w.chat.send(w.conversationId, '', '', { attachments: [attachment] });
    await w.chat.send(w.conversationId, 'arkasında bekler');
    await w.settle();
    expect(w.chat.outbox.list().map((e) => e.state)).toEqual(['pending', 'pending']);
    expect(
      w.server.reference.probe(
        w.server.token(w.me),
        `/api/v1/conversations/${w.conversationId}/messages`,
      ).json,
    ).toMatchObject({ messages: [] });
  });
});

describe('a store newer than the client (T12)', () => {
  it('tells the app, and starts afresh once the user agreed', async () => {
    class Newer extends MemoryStorage {
      newer = true;
      override open(): Promise<void> {
        return this.newer ? Promise.reject(new StorageNewerError(2)) : super.open();
      }
      override async destroy(): Promise<void> {
        this.newer = false;
        await super.destroy();
      }
    }
    const storage = new Newer();
    const chat = createChatClient({
      endpoints: ['ws://n1.corp.example/ws'],
      baseUrl: 'https://yanki.corp.example',
      fetch: () => Promise.reject(new TypeError('offline')),
      getToken: () => Promise.resolve(''),
      deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
      userId: '0190f0a1-0000-7000-8000-00000000a11c',
      client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
      storage,
      webSocketFactory: () => {
        throw new Error('no network');
      },
      timers: { setTimeout: () => 0, clearTimeout: () => undefined, now: () => 0 },
    });
    const told: (number | undefined)[] = [];
    chat.on('storeNewer', (pending) => told.push(pending));
    await expect(chat.start()).rejects.toBeInstanceOf(StorageNewerError);
    expect(told).toEqual([2]);
    await chat.wipeNewerStore();
    expect(storage.newer).toBe(false);
    chat.stop();
  });
});
