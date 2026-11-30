import { describe, expect, it } from 'vitest';
import { MAX_DETACHED_RANGES, MemoryStorage, SyncEngine } from '../src/index.js';
import type { ChatApi, HistoryQuery, MessagePage, StoredMessage, TimerHost } from '../src/index.js';

/**
 * Jump to a seq (docs/m3-plan.md P19 f): a page around a target below the history frontier is a
 * detached range that moves neither `H`, `W`, `Wr` nor the read cursor; ranges that touch merge;
 * the least recently used goes beyond the bound; a range the live window reaches merges into it.
 * The convergence property rarely builds such ranges (its conversations hold their whole
 * history), so this pins them.
 */
const C = '0190f0a1-0000-7000-8000-00000000c0d1';
const ME = '0190f0a1-0000-7000-8000-0000000000a1';
const OTHER = '0190f0a1-0000-7000-8000-0000000000b2';
const LAST = 1_000;

let tick = 0;
// Every reading is later than the one before, so "least recently used" is well defined.
const timers: TimerHost = { setTimeout: () => 0, clearTimeout: () => undefined, now: () => ++tick };

function message(seq: number): StoredMessage {
  return {
    id: `0190f0a1-0000-7000-8000-${seq.toString(16).padStart(12, '0')}`,
    conversationId: C,
    seq: BigInt(seq),
    rev: 0n,
    senderId: OTHER,
    clientMsgId: `0190f0a1-0000-7000-9000-${seq.toString(16).padStart(12, '0')}`,
    body: `m${seq.toString()}`,
    metadata: '',
    createdAt: seq,
  };
}

function page(query: HistoryQuery): MessagePage {
  const limit = query.limit ?? 50;
  let from: number;
  let to: number;
  if (query.afterSeq !== undefined) {
    from = Number(query.afterSeq) + 1;
    to = Math.min(LAST, from + limit - 1);
  } else {
    to = query.beforeSeq === undefined ? LAST : Number(query.beforeSeq) - 1;
    from = Math.max(1, to - limit + 1);
  }
  const messages = [];
  for (let seq = from; seq <= to; seq += 1) messages.push(message(seq));
  return { messages, rangeFrom: BigInt(from), rangeTo: BigInt(to), hasMore: from > 1 };
}

async function setup(): Promise<{ engine: SyncEngine; storage: MemoryStorage }> {
  const storage = new MemoryStorage();
  await storage.open();
  const held = [];
  for (let seq = 901; seq <= LAST; seq += 1) held.push(message(seq));
  await storage.write({
    putConversations: [
      {
        id: C,
        synced: true,
        type: 'group',
        role: 'member',
        lastSeq: BigInt(LAST),
        lastRev: 0n,
        lastReadSeq: 950n,
        visibleFromSeq: 1n,
        membersRev: 1n,
        historyFrontier: 900n,
        seqWatermark: BigInt(LAST),
        revWatermark: 0n,
        seqApplied: [],
        revApplied: [],
        membersStale: false,
      },
    ],
    putMessages: held,
  });
  const api = { history: (_id: string, query: HistoryQuery) => Promise.resolve(page(query)) };
  const engine = new SyncEngine({ storage, api: api as unknown as ChatApi, timers });
  await engine.open(ME);
  return { engine, storage };
}

describe('detached ranges', () => {
  it('hold a jump target apart from the live window', async () => {
    const { engine, storage } = await setup();
    const result = await engine.loadAround(C, 500n);
    expect(result).toEqual({ range: { from: 476n, to: 525n }, hasOlder: true, hasNewer: true });
    const c = engine.conversation(C);
    expect([c?.historyFrontier, c?.seqWatermark, c?.lastReadSeq]).toEqual([900n, 1000n, 950n]);
    expect(c?.detachedRanges?.map((r) => [r.from, r.to])).toEqual([[476n, 525n]]);
    expect(await storage.listMessages(C, { afterSeq: 475n, limit: 60 })).toHaveLength(60);

    // Growing a range until it touches another merges them.
    await engine.loadAround(C, 600n);
    const grown = await engine.loadAround(C, 525n, 'newer', 50);
    expect(grown.range).toEqual({ from: 476n, to: 625n });
    expect(engine.conversation(C)?.detachedRanges).toHaveLength(1);

    // Beyond the bound the least recently used range goes, messages included.
    for (let i = 0; i < MAX_DETACHED_RANGES; i += 1)
      await engine.loadAround(C, BigInt(50 + 40 * i), 'around', 10);
    const ranges = engine.conversation(C)?.detachedRanges ?? [];
    expect(ranges).toHaveLength(MAX_DETACHED_RANGES);
    expect(ranges.some((r) => r.from === 476n)).toBe(false);
    expect(await storage.listMessages(C, { afterSeq: 475n, limit: 1 })).toEqual([
      expect.objectContaining({ seq: 901n }),
    ]);
  });

  it('merge into the live window when the frontier reaches them', async () => {
    const { engine } = await setup();
    await engine.loadAround(C, 860n, 'around', 20);
    expect(engine.conversation(C)?.detachedRanges?.map((r) => [r.from, r.to])).toEqual([
      [851n, 870n],
    ]);
    await engine.loadOlder(C, 30); // 871 … 900: touches the range
    const c = engine.conversation(C);
    expect(c?.historyFrontier).toBe(850n);
    expect(c?.detachedRanges).toBeUndefined();
    expect(c?.seqWatermark).toBe(1000n);
  });
});
