import { create } from '@bufbuild/protobuf';
import { timestampFromMs } from '@bufbuild/protobuf/wkt';
import { DeliveryPath, ServerFrameSchema, WelcomeSchema } from '@yanki/protocol/v1';
import type { ServerFrame } from '@yanki/protocol/v1';
import { createFakeClock, flush } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import type { ChatApi } from '../src/api/client.js';
import type { SyncConversation, SyncResult } from '../src/api/types.js';
import { MemoryStorage, SyncEngine } from '../src/index.js';
import type { StoredMessage } from '../src/storage/Storage.js';

/**
 * docs/protocol.md "Kapı ve tampon", "Sınırın altında bir kez daha" (m5-plan P34): after a
 * conversation's gate opened, a live event at or below its replay bound may arrive once more. The
 * client treats it like any event below its cursor: no state changes and nothing is raised that
 * an unread badge or a notification could hang on (the web's notifier reads the store's views).
 */

const USER = '0190f5b4-0000-7000-8000-000000000001';
const PEER = '0190f5b4-0000-7000-8000-000000000002';
const CONV = '0190f5b4-0000-7000-8000-0000000000c1';

function messageId(seq: bigint): string {
  return `0190f5b4-0000-7000-8000-${seq.toString().padStart(12, '0')}`;
}

/** The server's messages: 11 was edited (rev 1) before the reconnect, 12 mentions the user. */
function message(seq: bigint, current = true): StoredMessage {
  const m: StoredMessage = {
    id: messageId(seq),
    conversationId: CONV,
    seq,
    rev: 0n,
    senderId: PEER,
    clientMsgId: messageId(seq + 1_000n),
    body: `m${seq.toString()}`,
    metadata: '',
    createdAt: 1_725_540_000_000 + Number(seq),
  };
  if (seq === 11n && current) {
    m.rev = 1n;
    m.body = 'm11 edited';
  }
  if (seq === 12n) m.mentions = { userIds: [USER], everyone: false };
  return m;
}

function frame(
  kind: 'messageAppended' | 'messageChanged',
  m: StoredMessage,
  path: DeliveryPath,
): ServerFrame {
  return create(ServerFrameSchema, {
    body: {
      case: kind,
      value: {
        path,
        message: {
          id: m.id,
          conversationId: m.conversationId,
          seq: m.seq,
          rev: m.rev,
          senderId: m.senderId,
          clientMsgId: m.clientMsgId,
          body: m.body,
          metadata: m.metadata,
          createdAt: timestampFromMs(m.createdAt),
          ...(m.mentions === undefined ? {} : { mentions: m.mentions }),
        },
      },
    },
  });
}

function row(lastSeq: bigint, lastRev: bigint): SyncConversation {
  return {
    id: CONV,
    type: 'group',
    role: 'member',
    lastSeq,
    lastRev,
    lastReadSeq: 0n,
    visibleFromSeq: 1n,
    membersRev: 1n,
  };
}

describe('a live repeat at or below the replay bound (P34)', () => {
  it('changes no state and raises nothing, before or after the ReplayComplete', async () => {
    const clock = createFakeClock();
    const storage = new MemoryStorage();
    const api = {
      sync: (): Promise<SyncResult> =>
        Promise.resolve({ conversations: [row(12n, 1n)], serverTime: 0 }),
      history: (_id: string, query: { afterSeq?: bigint } = {}) => {
        const from = (query.afterSeq ?? 0n) + 1n;
        const messages: StoredMessage[] = [];
        for (let seq = from; seq <= 12n; seq += 1n) messages.push(message(seq));
        return Promise.resolve({ messages, rangeFrom: from, rangeTo: 12n, hasMore: false });
      },
      changes: (_id: string, sinceRev: bigint) =>
        Promise.resolve({ changes: [], rangeFromRev: sinceRev + 1n, rangeToRev: sinceRev }),
    } as unknown as ChatApi;
    const engine = new SyncEngine({ storage, api, timers: clock, random: () => 0 });
    const settle = async (ms: number): Promise<void> => {
      for (let i = 0; i < 10; i += 1) await flush();
      await clock.advanceAsync(ms);
      for (let i = 0; i < 10; i += 1) await flush();
    };
    const state = async () => ({
      conversation: structuredClone(engine.conversation(CONV)),
      messages: await storage.listMessages(CONV, { afterSeq: 0n, limit: 1_000 }),
      unreadExclusions: engine.unreadExclusions(CONV, 0n, 12n),
      unseenThreads: engine.unseenThreads(),
    });

    await engine.open(USER);
    await engine.applySync({ conversations: [row(10n, 0n)], serverTime: 0 }, new Map());
    engine.resume();
    await engine.handleOpen(create(WelcomeSchema, { userId: USER }));

    // The replay: 11 at its current state (rev 1), 12, the change of 11, then (after C's gate
    // opened, while the connection's ReplayComplete is still ahead) the stale live copies.
    engine.handleFrame(frame('messageAppended', message(11n), DeliveryPath.REPLAY));
    engine.handleFrame(frame('messageAppended', message(12n), DeliveryPath.REPLAY));
    engine.handleFrame(frame('messageChanged', message(11n), DeliveryPath.REPLAY));
    await settle(0);
    const replayed = await state();
    // Every message frame edits its conversation's row, and the engine names the conversation in
    // `changed.conversations` even when the row comes out equal (asserted by value below): views
    // rebuilt from an equal row are equal, and the web's notifier acts only on a grown `lastSeq`.
    // A message-level change, a removal or an Activity item would be something to hang on.
    // Not pinned here, open with the lead (P34 follow-up): the empty `changed.conversations`
    // entry itself, and the store's `onFrame`, which ends the sender's typing indicator on every
    // appended frame, a repeat included.
    const raised: string[] = [];
    engine.on('changed', (change) => {
      if (change.messages.length > 0 || change.removed.length > 0) raised.push('changed');
    });
    for (const event of ['activity', 'outboxResolved', 'operations', 'readBehind'] as const) {
      engine.on(event, () => raised.push(event));
    }
    const repeats = (): void => {
      // The live new-message frame of 11 carries rev 0: older than what the replay brought.
      engine.handleFrame(frame('messageAppended', message(11n, false), DeliveryPath.UNSPECIFIED));
      engine.handleFrame(frame('messageAppended', message(12n), DeliveryPath.UNSPECIFIED));
      engine.handleFrame(frame('messageChanged', message(11n), DeliveryPath.UNSPECIFIED));
    };
    repeats();
    await settle(0);
    expect(raised).toEqual([]);
    expect(await state()).toEqual(replayed);

    engine.handleFrame(
      create(ServerFrameSchema, {
        body: {
          case: 'replayComplete',
          value: { cursors: [{ conversationId: CONV, throughSeq: 12n, throughRev: 1n }] },
        },
      }),
    );
    await settle(5_000);
    const completed = await state();
    expect(completed.conversation?.seqWatermark).toBe(12n);
    expect(completed.conversation?.revWatermark).toBe(1n);
    expect(completed.messages.map((m) => [m.seq, m.rev, m.body])).toEqual([
      [11n, 1n, 'm11 edited'],
      [12n, 0n, 'm12'],
    ]);

    // And after it, the same copies once more.
    raised.length = 0;
    repeats();
    await settle(5_000);
    expect(raised).toEqual([]);
    expect(await state()).toEqual(completed);
    engine.dispose();
  });
});
