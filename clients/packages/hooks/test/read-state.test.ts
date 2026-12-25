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
    // Seen to the window's last row while it does not reach the newest message: not W.
    const last = seqs(window).at(-1) ?? 0n;
    window.markSeen(last);
    await until(r.clock, () => r.chat.engine.idle, 'read sent');
    expect(r.chat.store.conversation(r.conversationId)?.lastReadSeq).toBe(last);
    expect(last).toBeLessThan(BigInt(first.seq) + 60n);
  });

  test('a member added without the history opens at the first visible unread', async () => {
    const r = rig();
    const them = r.server.actor(r.other);
    const late = r.server.addUser('late');
    for (let i = 0; i < 150; i++) them.send(r.conversationId, 'before');
    r.server.addMembers(r.other, r.conversationId, [late], false);
    const first = them.send(r.conversationId, 'first visible');
    for (let i = 0; i < 60; i++) them.send(r.conversationId, 'later');
    const chat = createChatClient({
      endpoints: ['ws://n1.corp.example/ws'],
      baseUrl: 'https://yanki.corp.example',
      fetch: r.server.fetch,
      getToken: () => Promise.resolve(r.server.token(late)),
      deviceId: '0b6f2d4e-8a17-4c39-b5e2-3d9a7c1f6e48',
      userId: late,
      client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
      storage: new MemoryStorage(),
      webSocketFactory: r.server.webSocketFactory,
      timers: r.clock,
      supportedFeatureLevel: FEATURE_LEVEL_M3,
    });
    running = { chat };
    const window = await open({ ...r, chat });
    expect(window.getSnapshot().placement.key).toBe(`m:${first.id}`);
    expect(chat.store.conversation(r.conversationId)?.lastReadSeq).toBe(BigInt(first.seq) - 1n);
  });

  test('the network gone mid-search: the newest messages held, and nothing seen moves the cursor', async () => {
    const r = rig();
    const them = r.server.actor(r.other);
    const root = them.send(r.conversationId, 'root');
    r.server.actor(r.self).markRead(r.conversationId, root.seq);
    for (let i = 0; i < 120; i++) them.send(r.conversationId, 'reply', { parentId: root.id });
    const first = them.send(r.conversationId, 'first unread');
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

    // The connection opens anew: the search is made again and the window placed at the first
    // unread; the cursor moves only with what is seen there.
    r.offline.after = Number.POSITIVE_INFINITY;
    r.server.dropClients();
    await until(
      r.clock,
      () => window.getSnapshot().placement.key === `m:${first.id}` && r.chat.engine.idle,
      'placed at the first unread after the reconnect',
    );
    expect(r.chat.store.conversation(r.conversationId)?.lastReadSeq).toBe(BigInt(root.seq));
    window.markSeen(BigInt(first.seq));
    await until(
      r.clock,
      () => r.chat.store.conversation(r.conversationId)?.lastReadSeq === BigInt(first.seq),
      'read to the first unread',
    );
  });

  test('a hole of the live window above W is filled before a root above it is chosen', async () => {
    const r = rig();
    const them = r.server.actor(r.other);
    const root = them.send(r.conversationId, 'root');
    r.server.actor(r.self).markRead(r.conversationId, root.seq);
    await r.chat.start();
    await until(r.clock, () => r.chat.store.getState().listSynced, 'the first /sync');
    // The first unread root's live frame is lost; the next one arrives: a hole below it.
    r.server.chaos.loss = 1;
    const first = them.send(r.conversationId, 'first unread');
    r.server.chaos.loss = 0;
    const later = them.send(r.conversationId, 'later');
    for (let i = 0; i < 10; i++) await flush();
    const view = r.chat.store.conversation(r.conversationId);
    expect(view?.lastSeq).toBe(BigInt(later.seq));
    expect(view?.seqWatermark).toBe(BigInt(root.seq));

    const window = new TimelineWindow(r.chat, r.conversationId, 50, {
      at: 'unread',
      after: BigInt(root.seq),
    });
    running = { chat: r.chat, window };
    window.start();
    for (let i = 0; i < 40 && !window.getSnapshot().loaded; i++) await flush();
    expect(window.getSnapshot().placement.key).toBe(`m:${first.id}`);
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

  // The newest root seen while the page is not readable: held.
  window.setReadable(false);
  window.markSeen(2n);
  await r.clock.advanceAsync(1_500);
  await flush();
  expect(view()?.lastReadSeq).toBe(1n);

  // Readable again, the newest root seen at the end of the window: W (3), the reply included.
  window.setReadable(true);
  await until(r.clock, () => view()?.lastReadSeq === 3n && r.chat.engine.idle, 'read to W');
  expect(view()?.unread).toBe(0n);
  expect(view()?.mentionCount).toBe(0);
});

test('a reply arriving while the reader is at the end moves the cursor to the new W', async () => {
  const r = rig();
  const them = r.server.actor(r.other);
  const roots = [];
  for (let i = 0; i < 60; i++) roots.push(them.send(r.conversationId, 'root'));
  r.server.actor(r.self).markRead(r.conversationId, 60);
  const window = await open(r);
  expect(seqs(window)).not.toContain(1n);
  window.markSeen(60n);
  await r.clock.advanceAsync(1_500);
  const view = () => r.chat.store.conversation(r.conversationId);
  // A reply to a root outside the window: the rows stay as they are, no new seen report comes.
  const oldest = roots[0];
  if (oldest === undefined) throw new Error('no root');
  them.send(r.conversationId, 'answer', { parentId: oldest.id, mentions: [r.self] });
  await until(r.clock, () => view()?.lastReadSeq === 61n && r.chat.engine.idle, 'read to W');
  expect(view()?.mentionCount).toBe(0);
});

test('an open window forgets what it saw when the store was restored (rule 6)', async () => {
  const r = rig();
  const them = r.server.actor(r.other);
  for (let i = 0; i < 10; i++) them.send(r.conversationId, 'old line');
  const window = await open(r);
  window.markSeen(10n);
  const stored = () =>
    r.server.truth(r.self).conversations.find((c) => c.id === r.conversationId)?.lastReadSeq;
  await until(r.clock, () => stored() === '10' && r.chat.engine.idle, 'read to 10');

  // Away across the restore: the server's cursor is back at 5, the seqs it gives out are new ones.
  r.server.dropClients();
  const { conversations } = r.server.reference as unknown as {
    conversations: Map<string, { members: Map<string, { lastReadSeq: number }> }>;
  };
  const member = conversations.get(r.conversationId)?.members.get(r.self);
  if (member === undefined) throw new Error('no member');
  member.lastReadSeq = 5;
  r.server.reference.lineage = 'after-restore';
  for (let i = 0; i < 10; i++) them.send(r.conversationId, 'new line');
  let restored = false;
  r.chat.engine.on('restored', () => {
    restored = true;
    // The list still draws the old rows and reports them until the window is placed anew.
    window.markSeen(10n);
  });
  const before = window.getSnapshot().placement.epoch;
  await until(r.clock, () => restored, 'the new line');
  await until(
    r.clock,
    () => window.getSnapshot().placement.epoch > before && r.chat.engine.idle,
    'placed again',
  );
  await r.clock.advanceAsync(5_000);
  expect(stored()).toBe('5');
  const { placement, entries } = window.getSnapshot();
  const first = entries.find((entry) => entry.key === placement.key);
  expect(first?.kind === 'message' ? first.message.seq : undefined).toBe(6n);
  // What is seen from here on is read.
  window.markSeen(7n);
  await until(r.clock, () => stored() === '7', 'read to 7');
});
