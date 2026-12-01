import { create } from '@bufbuild/protobuf';
import { timestampFromMs } from '@bufbuild/protobuf/wkt';
import { ChatMessageSchema, MessageAppendedSchema, ServerFrameSchema } from '@yanki/protocol/v1';
import { describe, expect, it } from 'vitest';
import { MemoryStorage, SyncEngine } from '../src/index.js';
import type { ChatApi, StoredMessage, TimerHost } from '../src/index.js';
import type { MessagePage } from '../src/api/types.js';
import { viewsOf } from '../src/store/views.js';

/**
 * A diagnostic measurement, not a gate (docs/m3-plan.md §6: numbers on a shared machine show a
 * regression or its absence). Off by default; `YANKI_PERF=1 pnpm vitest run test/engine-perf`
 * prints, for a store that holds 100,000 messages of one conversation: the time to apply a
 * history page of 100 messages (20 pages, each below the previous one), the time to apply a
 * burst of 1,000 live `MessageAppended` frames, the time to apply a thread-heavy burst (100 new
 * roots, then 900 replies to them above the read cursor, every tenth mentioning the user), and the
 * time to build the views of those 100 roots with their derived thread summaries. Each figure is
 * the worst of five runs.
 */
const RUN = process.env.YANKI_PERF === '1';
const HELD = 100_000;
const BASE = 50_000; // held seqs are BASE+1 … BASE+HELD; history pages are read below BASE
const CONVERSATION = '0190f0a1-0000-7000-8000-00000000c0c1';
const USER = '0190f0a1-0000-7000-8000-0000000000a1';
const OTHER = '0190f0a1-0000-7000-8000-0000000000b2';

const idleTimers: TimerHost = {
  setTimeout: () => 0,
  clearTimeout: () => undefined,
  now: () => 1_780_000_000_000,
};

function id(n: number): string {
  return `0190f0a1-0000-7000-8000-${n.toString(16).padStart(12, '0')}`;
}

function liveFrame(m: StoredMessage, n: number) {
  return create(ServerFrameSchema, {
    id: id(20_000_000 + n),
    body: {
      case: 'messageAppended',
      value: create(MessageAppendedSchema, {
        message: create(ChatMessageSchema, {
          id: m.id,
          conversationId: m.conversationId,
          seq: m.seq,
          senderId: m.senderId,
          clientMsgId: m.clientMsgId,
          body: m.body,
          createdAt: timestampFromMs(m.createdAt),
          ...(m.parentId === undefined ? {} : { parentId: m.parentId }),
          ...(m.mentions === undefined ? {} : { mentions: m.mentions }),
        }),
      }),
    },
  });
}

function message(seq: number): StoredMessage {
  return {
    id: id(seq),
    conversationId: CONVERSATION,
    seq: BigInt(seq),
    rev: 0n,
    senderId: OTHER,
    clientMsgId: id(10_000_000 + seq),
    body: `message ${seq.toString()} with an ordinary length of text in it`,
    metadata: '',
    createdAt: 1_780_000_000_000 + seq,
  };
}

async function seeded(): Promise<{ storage: MemoryStorage; engine: SyncEngine }> {
  const storage = new MemoryStorage();
  await storage.open();
  const batch: StoredMessage[] = [];
  for (let seq = BASE + 1; seq <= BASE + HELD; seq += 1) batch.push(message(seq));
  await storage.write({
    putConversations: [
      {
        id: CONVERSATION,
        synced: true,
        type: 'group',
        role: 'member',
        lastSeq: BigInt(BASE + HELD),
        lastRev: 0n,
        lastReadSeq: BigInt(BASE + HELD),
        visibleFromSeq: 1n,
        membersRev: 1n,
        historyFrontier: BigInt(BASE),
        seqWatermark: BigInt(BASE + HELD),
        revWatermark: 0n,
        seqApplied: [],
        revApplied: [],
        membersStale: false,
      },
    ],
    putMessages: batch,
  });
  const engine = new SyncEngine({
    storage,
    api: {} as ChatApi,
    timers: idleTimers,
    random: () => 0.5,
  });
  await engine.open(USER);
  return { storage, engine };
}

async function untilIdle(engine: SyncEngine): Promise<void> {
  while (!engine.idle) await new Promise((resolve) => setImmediate(resolve));
}

describe.skipIf(!RUN)('engine cost on a store of 100,000 messages (diagnostic)', () => {
  it('measures a history page and a burst of live events', { timeout: 600_000 }, async () => {
    const pages: number[] = [];
    const bursts: number[] = [];
    const threadBursts: number[] = [];
    const rootViews: number[] = [];
    for (let run = 0; run < 5; run += 1) {
      const { engine } = await seeded();
      // 20 history pages of 100, each just below the frontier.
      let worstPage = 0;
      for (let page = 0; page < 20; page += 1) {
        const top = BASE - page * 100;
        const messages = [];
        for (let seq = top - 99; seq <= top; seq += 1) messages.push(message(seq));
        const result: MessagePage = {
          messages,
          rangeFrom: BigInt(top - 99),
          rangeTo: BigInt(top),
          hasMore: true,
        };
        const started = performance.now();
        await engine.applyHistoryPage(
          CONVERSATION,
          { beforeSeq: BigInt(top + 1), limit: 100 },
          result,
        );
        worstPage = Math.max(worstPage, performance.now() - started);
      }
      pages.push(worstPage);
      // 1,000 live frames at once.
      const frames = [];
      for (let i = 1; i <= 1_000; i += 1) frames.push(liveFrame(message(BASE + HELD + i), i));
      const started = performance.now();
      for (const frame of frames) engine.handleFrame(frame);
      await untilIdle(engine);
      bursts.push(performance.now() - started);
      expect(engine.conversation(CONVERSATION)?.seqWatermark).toBe(BigInt(BASE + HELD + 1_000));
      // A thread-heavy burst above the read cursor: 100 roots, then 900 replies to them.
      const first = BASE + HELD + 1_001;
      const roots: StoredMessage[] = [];
      const threadFrames = [];
      for (let i = 0; i < 1_000; i += 1) {
        const m = message(first + i);
        if (i < 100) roots.push(m);
        else {
          m.parentId = roots[i % 100]?.id ?? '';
          if (i % 10 === 0) m.mentions = { userIds: [USER], everyone: false };
        }
        threadFrames.push(liveFrame(m, 1_000 + i));
      }
      const threadStarted = performance.now();
      for (const frame of threadFrames) engine.handleFrame(frame);
      await untilIdle(engine);
      threadBursts.push(performance.now() - threadStarted);
      expect(engine.conversation(CONVERSATION)?.seqWatermark).toBe(BigInt(first + 999));
      // The views of the 100 roots, each with its derived summary.
      const viewStarted = performance.now();
      const views = await viewsOf(engine, CONVERSATION, roots, [], USER);
      rootViews.push(performance.now() - viewStarted);
      expect(views[0]?.thread?.replyCount).toBe(9);
      engine.dispose();
    }
    const fmt = (values: number[]): string =>
      `worst ${Math.max(...values).toFixed(1)} ms, runs ${values.map((v) => v.toFixed(1)).join(' / ')}`;
    console.log(`history page of 100 (worst of 20 pages per run): ${fmt(pages)}`);
    console.log(`burst of 1,000 live MessageAppended: ${fmt(bursts)}`);
    console.log(`thread-heavy burst (100 roots + 900 replies): ${fmt(threadBursts)}`);
    console.log(`views of 100 roots with derived summaries: ${fmt(rootViews)}`);
  });
});
