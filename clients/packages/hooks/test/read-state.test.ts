// The read state against the real client and the fake server (docs/m3-plan.md P20 (ha) 1 and 2):
// a conversation opens at its first unread message however far back that lies, and reading to
// the end moves the read cursor to the contiguous watermark W.
import { createChatClient, FEATURE_LEVEL_M3, MemoryStorage } from '@yanki/core';
import type { ChatClient } from '@yanki/core';
import { createFakeClock, flush, startFakeChatServer } from '@yanki/test-utils';
import type { FakeChatServer, FakeClock } from '@yanki/test-utils';
import { afterEach, describe, expect, test } from 'vitest';
import { TimelineWindow } from '../src/index.js';

interface Rig {
  readonly clock: FakeClock;
  readonly server: FakeChatServer;
  readonly self: string;
  readonly other: string;
  readonly conversationId: string;
  readonly chat: ChatClient;
  /** History pages the client asked for. */
  readonly pages: string[];
  /** Once this many history pages were asked for, every further one fails (the network is gone). */
  readonly offline: { after: number };
}

let running: { chat: ChatClient; window?: TimelineWindow } | undefined;

afterEach(() => {
  running?.window?.stop();
  running?.chat.stop();
  running = undefined;
});

function rig(): Rig {
  const clock = createFakeClock();
  const server = startFakeChatServer({
    featureLevel: 3,
    limits: { userSendBurst: 10_000, userSendPerSecond: 10_000 },
  });
  const self = server.addUser('self');
  const other = server.addUser('other');
  const conversationId = server.createGroup(other, [self]);
  const pages: string[] = [];
  const offline = { after: Number.POSITIVE_INFINITY };
  const chat = createChatClient({
    endpoints: ['ws://n1.corp.example/ws'],
    baseUrl: 'https://yanki.corp.example',
    fetch: (url, init) => {
      const path = url;
      if (/\/messages(\?|$)/.test(path)) {
        pages.push(path);
        if (pages.length > offline.after) return Promise.reject(new TypeError('network'));
      }
      return server.fetch(url, init);
    },
    getToken: () => Promise.resolve(server.token(self)),
    deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
    userId: self,
    client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
    storage: new MemoryStorage(),
    webSocketFactory: server.webSocketFactory,
    timers: clock,
    supportedFeatureLevel: FEATURE_LEVEL_M3,
  });
  running = { chat };
  return { clock, server, self, other, conversationId, chat, pages, offline };
}

async function until(clock: FakeClock, condition: () => boolean, what: string): Promise<void> {
  for (let i = 0; i < 400; i++) {
    if (condition()) return;
    await clock.advanceAsync(50);
    for (let j = 0; j < 5; j++) await flush();
  }
  throw new Error(`not reached: ${what}`);
}

/** Starts the client and opens the conversation as the web does (`unread` when there is any). */
async function open(r: Rig): Promise<TimelineWindow> {
  await r.chat.start();
  await until(r.clock, () => r.chat.store.getState().listSynced, 'the first /sync');
  const view = r.chat.store.conversation(r.conversationId);
  if (view === undefined) throw new Error('no conversation');
  const window = new TimelineWindow(
    r.chat,
    r.conversationId,
    50,
    view.unread > 0n ? { at: 'unread', after: view.lastReadSeq } : { at: 'latest' },
  );
  if (running !== undefined) running.window = window;
  window.start();
  await until(r.clock, () => window.getSnapshot().loaded && r.chat.engine.idle, 'placed');
  return window;
}

function seqs(window: TimelineWindow): bigint[] {
  return window
    .getSnapshot()
    .entries.flatMap((entry) => (entry.kind === 'message' ? [entry.message.seq] : []));
}

describe('a conversation opens at its first unread message, however far back', () => {
  // The cursor is at 1; then 120 seq that are no unread root of another user, then the first
  // one (seq 122), then 60 more roots: the ~50 seq read around the cursor hold none of them.
  test.each(['replies', 'own replies', 'deleted roots'] as const)('past %s', async (filler) => {
    const r = rig();
    const them = r.server.actor(r.other);
    const me = r.server.actor(r.self);
    const root = them.send(r.conversationId, 'root');
    me.markRead(r.conversationId, root.seq);
    for (let i = 0; i < 120; i++) {
      if (filler === 'replies') them.send(r.conversationId, 'reply', { parentId: root.id });
      else if (filler === 'own replies') me.send(r.conversationId, 'mine', { parentId: root.id });
      else them.delete(r.conversationId, them.send(r.conversationId, 'gone').id);
    }
    const first = them.send(r.conversationId, 'first unread');
    for (let i = 0; i < 60; i++) them.send(r.conversationId, 'later');

    const window = await open(r);
    const snapshot = window.getSnapshot();
    expect(snapshot.placement.key).toBe(`m:${first.id}`);
    expect(seqs(window)).toContain(BigInt(first.seq));
    expect(snapshot.hasNewer).toBe(true);
    // The rows shown move the cursor only to what was seen.
    window.markSeen(BigInt(first.seq));
    await until(r.clock, () => r.chat.engine.idle, 'read sent');
    expect(r.chat.store.conversation(r.conversationId)?.lastReadSeq).toBe(BigInt(first.seq));
    // The search's cost: the page around the cursor, then one newer page of 100 seq.
    expect(r.pages.length).toBeLessThanOrEqual(3);
  });

  test('the network gone mid-search: the newest messages held, and nothing seen moves the cursor', async () => {
    const r = rig();
    const them = r.server.actor(r.other);
    const root = them.send(r.conversationId, 'root');
    r.server.actor(r.self).markRead(r.conversationId, root.seq);
    for (let i = 0; i < 120; i++) them.send(r.conversationId, 'reply', { parentId: root.id });
    them.send(r.conversationId, 'first unread');
    for (let i = 0; i < 60; i++) them.send(r.conversationId, 'later');
    await r.chat.start();
    await until(r.clock, () => r.chat.store.getState().listSynced, 'the first /sync');
    // The newest page is held (an earlier visit); the search reads the page around the cursor
    // (the two requests of `around`), then the network is gone.
    await r.chat.loadOlder(r.conversationId, 50);
    r.offline.after = r.pages.length + 2;
    const window = new TimelineWindow(r.chat, r.conversationId, 50, {
      at: 'unread',
      after: BigInt(root.seq),
    });
    running = { chat: r.chat, window };
    window.start();
    await until(r.clock, () => window.getSnapshot().loaded, 'placed');
    expect(window.getSnapshot().hasNewer).toBe(false);
    const newest = seqs(window).at(-1);
    expect(newest).toBe(182n);
    window.markSeen(182n);
    await r.clock.advanceAsync(2_000);
    await flush();
    expect(r.chat.store.conversation(r.conversationId)?.lastReadSeq).toBe(BigInt(root.seq));
  });
});

test('reading to the end moves the read cursor to W: the replies above the newest root are read, the mention count resets', async () => {
  const r = rig();
  const them = r.server.actor(r.other);
  them.send(r.conversationId, 'one');
  const two = them.send(r.conversationId, 'two', { mentions: [r.self] });
  // The newest seq is a reply mentioning the user.
  them.send(r.conversationId, 'answer', { parentId: two.id, mentions: [r.self] });
  const window = await open(r);
  expect(seqs(window)).toEqual([1n, 2n]);
  const view = () => r.chat.store.conversation(r.conversationId);
  expect(view()?.mentionCount).toBe(2);

  // The newest root not seen yet: the cursor goes only to what was seen.
  window.markSeen(1n);
  await until(r.clock, () => view()?.lastReadSeq === 1n, 'read to 1');
  await r.clock.advanceAsync(1_500);

  // The newest root seen at the end of the window: W (3), the reply included.
  window.markSeen(2n);
  await until(r.clock, () => view()?.lastReadSeq === 3n && r.chat.engine.idle, 'read to W');
  expect(view()?.unread).toBe(0n);
  expect(view()?.mentionCount).toBe(0);
});
