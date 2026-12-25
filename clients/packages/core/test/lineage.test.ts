import { create } from '@bufbuild/protobuf';
import { WelcomeSchema } from '@yanki/protocol/v1';
import { createFakeClock, flush } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import type { ChatApi } from '../src/api/client.js';
import type { SyncConversation, SyncResult } from '../src/api/types.js';
import { MemoryStorage, SyncEngine } from '../src/index.js';
import type { StoredMessage } from '../src/storage/Storage.js';
import { createChatHarness } from './chat-harness.js';

/** `/sync`'s `lineage` (docs/protocol.md "Tarihçe soyu (`lineage`)"): a store that went back and grew again. */

const USER = '0190f5b4-0000-7000-8000-000000000001';
const PEER = '0190f5b4-0000-7000-8000-000000000002';
const CONV = '0190f5b4-0000-7000-8000-0000000000c1';

/** A message of a line of history: the restore gives `seq` out again, to another message. */
function message(seq: bigint, line: number): StoredMessage {
  const id = `0190f5b4-0000-7000-${(8000 + line).toString()}-${seq.toString().padStart(12, '0')}`;
  return {
    id,
    conversationId: CONV,
    seq,
    rev: 0n,
    senderId: PEER,
    clientMsgId: id,
    body: `line ${line.toString()} m${seq.toString()}`,
    metadata: '',
    createdAt: 1_725_540_000_000 + Number(seq),
  };
}

/** Seqs up to 100 are in the backup; the later ones belong to the server's current line. */
function setup(storage = new MemoryStorage()) {
  const clock = createFakeClock();
  const server = { line: 1, lastSeq: 110n, lastReadSeq: 100n, lineage: 'a' as string | undefined };
  const at = (seq: bigint): StoredMessage => message(seq, seq <= 100n ? 0 : server.line);
  const calls = { sync: 0 };
  const api = {
    sync: (): Promise<SyncResult> => {
      calls.sync += 1;
      const row: SyncConversation = {
        id: CONV,
        type: 'group',
        role: 'member',
        lastSeq: server.lastSeq,
        lastRev: 0n,
        lastReadSeq: server.lastReadSeq,
        visibleFromSeq: 1n,
        membersRev: 1n,
      };
      const result: SyncResult = { conversations: [row], serverTime: 0 };
      if (server.lineage !== undefined) result.lineage = server.lineage;
      return Promise.resolve(result);
    },
    history: (_id: string, query: { afterSeq?: bigint; beforeSeq?: bigint; limit?: number }) => {
      const limit = BigInt(query.limit ?? 50);
      let from = (query.afterSeq ?? 0n) + 1n;
      let to = query.beforeSeq === undefined ? server.lastSeq : query.beforeSeq - 1n;
      if (query.afterSeq === undefined && to - from + 1n > limit) from = to - limit + 1n;
      else if (to - from + 1n > limit) to = from + limit - 1n;
      const messages: StoredMessage[] = [];
      for (let seq = from; seq <= to; seq += 1n) messages.push(at(seq));
      return Promise.resolve({ messages, rangeFrom: from, rangeTo: to, hasMore: from > 1n });
    },
    changes: (_id: string, sinceRev: bigint) =>
      Promise.resolve({ changes: [], rangeFromRev: sinceRev + 1n, rangeToRev: sinceRev }),
  } as unknown as ChatApi;

  const start = () => {
    const engine = new SyncEngine({ storage, api, timers: clock, random: () => 0 });
    const behind: bigint[] = [];
    engine.on('readBehind', (_id, seq) => behind.push(seq));
    const settle = async (): Promise<void> => {
      for (let i = 0; i < 20; i += 1) await flush();
      await clock.advanceAsync(5_000);
      for (let i = 0; i < 20; i += 1) await flush();
    };
    const connect = async (): Promise<void> => {
      await engine.open(USER);
      engine.resume();
      await engine.handleOpen(create(WelcomeSchema, { userId: USER }));
      await settle();
    };
    return { engine, behind, settle, connect };
  };
  const held = async (): Promise<StoredMessage[]> =>
    storage.listMessages(CONV, { afterSeq: 0n, limit: 1_000 });
  return { server, storage, start, held, calls };
}

/** The client held seq 1..110 and read to the end; the server went back to 100 and grew to 112. */
async function awayAcrossRestore(t: ReturnType<typeof setup>): Promise<void> {
  const before = t.start();
  await before.connect();
  for (let more = true; more;) more = await before.engine.loadOlder(CONV, 50);
  await before.engine.markReadLocal(CONV, 110n);
  expect((await t.held()).length).toBe(110);
  before.engine.dispose();
  t.server.line = 2;
  t.server.lastSeq = 112n;
}

describe('a store restored from a backup that grew back past what the client held', () => {
  it("shows the server's messages, not the vanished ones, and pushes no old read cursor", async () => {
    const t = setup();
    await awayAcrossRestore(t);
    t.server.lineage = 'b';
    const back = t.start();
    await back.connect();
    await back.engine.loadOlder(CONV, 100);
    expect((await t.held()).filter((m) => m.seq > 100n)).toEqual(
      Array.from({ length: 12 }, (_, i) => message(BigInt(i + 101), 2)),
    );
    expect(back.engine.conversation(CONV)?.lastReadSeq).toBe(100n);
    expect(back.behind).toEqual([]);
    back.engine.dispose();

    // The value is kept: the next start on the same line drops nothing.
    const again = t.start();
    await again.connect();
    expect((await t.held()).length).toBeGreaterThan(12);
    again.engine.dispose();
  });

  it('drops nothing while no value is held or none is sent', async () => {
    const t = setup();
    t.server.lineage = undefined;
    const first = t.start();
    await first.connect();
    await first.engine.loadOlder(CONV, 50);
    first.engine.dispose();
    // The first value (a server upgraded to this version), then a node without one again.
    for (const lineage of ['a', undefined, 'a']) {
      t.server.lineage = lineage;
      const next = t.start();
      await next.connect();
      expect((await t.held()).length).toBe(50);
      next.engine.dispose();
    }
  });

  it.each([
    { store: 'was restored', lineage: 'after-restore', read: '0' },
    { store: 'is the same', lineage: 'reference', read: '3' },
  ])(
    'sends the unsent message, and a read of the time away only as far as it holds: the store $store',
    async ({ lineage, read }) => {
      const h = createChatHarness();
      const peer = h.server.addUser('peer');
      const other = h.server.addUser('other');
      const unread = h.server.createGroup(peer, [h.userId]);
      const written = h.server.createGroup(other, [h.userId]);
      await h.start();
      for (let i = 0; i < 3; i += 1) h.server.actor(peer).send(unread, `m${i.toString()}`);
      await h.advance(5_000);
      expect(h.client.engine.conversation(unread)?.synced).toBe(true);

      h.server.dropClients();
      await h.settle();
      h.client.markRead(unread, 3n);
      const sent = h.client.send(written, 'kept').catch(() => undefined);
      await h.settle();
      expect((await h.storage.listOutbox()).map((e) => e.body)).toEqual(['kept']);
      h.server.reference.lineage = lineage;
      await h.quiesce();
      await sent;

      const truth = h.server.truth(h.userId);
      expect(truth.conversations.find((c) => c.id === unread)?.lastReadSeq).toBe(read);
      expect(await h.storage.listOutbox()).toEqual([]);
      await h.client.loadOlder(written);
      const mine = await h.storage.listMessages(written, { limit: 10 });
      expect(mine.map((m) => m.body)).toEqual(['kept']);
      h.dispose();
    },
  );

  it.each([
    { store: 'was restored', lineage: 'after-restore', read: '0' },
    { store: 'is the same', lineage: 'reference', read: '3' },
  ])(
    'holds a read made between Welcome and the first /sync back until that /sync: the store $store',
    async ({ lineage, read }) => {
      const h = createChatHarness();
      const peer = h.server.addUser('peer');
      const unread = h.server.createGroup(peer, [h.userId]);
      await h.start();
      for (let i = 0; i < 3; i += 1) h.server.actor(peer).send(unread, `m${i.toString()}`);
      await h.advance(5_000);

      const lastRead = (): unknown =>
        h.server.truth(h.userId).conversations.find((c) => c.id === unread)?.lastReadSeq;
      let synced = false;
      h.server.reference.lineage = lineage;
      h.server.dropClients();
      await h.settle();
      h.client.engine.on('synced', () => {
        synced = true;
      });
      for (let i = 0; i < 200 && h.client.ws.state !== 'open'; i += 1) await h.advance(50);
      expect([h.client.ws.state, synced]).toEqual(['open', false]);
      h.client.markRead(unread, 3n);
      await h.settle();
      // Shown at once, sent later.
      expect(h.client.engine.conversation(unread)?.lastReadSeq).toBe(3n);
      expect([lastRead(), synced]).toEqual(['0', false]);
      await h.advance(20_000);
      expect([lastRead(), synced]).toEqual([read, true]);
      h.dispose();
    },
  );
});
