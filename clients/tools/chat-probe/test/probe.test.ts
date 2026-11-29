import { describe, expect, it } from 'vitest';
import { checkConversation, checkSends } from '../src/probe.js';
import type { MessageKey } from '../src/probe.js';

const message = (seq: number, id = `m${seq.toString()}`, clientMsgId = `c${seq.toString()}`) =>
  ({ seq: BigInt(seq), id, senderId: 'u1', clientMsgId }) satisfies MessageKey;

const cursor = { synced: true, lastSeq: 3n, seqWatermark: 3n, appliedSpans: 0 };

// The verdict rests on these two functions; the live run's own failing case is --fault.
describe('chat-probe check', () => {
  it('passes equal states and finds a hole, a foreign id and a behind watermark', () => {
    const server = [message(1), message(2), message(3)];
    expect(checkConversation({ baseline: 0n, server, local: server, cursor })).toMatchObject({
      missing: 0,
      extra: 0,
      idMismatches: 0,
      cursorBehind: false,
      unknown: false,
    });
    const broken = checkConversation({
      baseline: 0n,
      server,
      local: [message(1), message(3, 'other'), message(4)],
      cursor: { ...cursor, seqWatermark: 2n, appliedSpans: 1 },
    });
    expect(broken).toMatchObject({ missing: 1, extra: 1, idMismatches: 1, cursorBehind: true });
  });

  it('counts lost, duplicated, reordered and not-once-resolved sends', () => {
    const sent = ['a', 'b', 'c', 'd'];
    const server = [message(1, 'x1', 'b'), message(2, 'x2', 'a'), message(3, 'x3', 'b')];
    const resolved = new Map([
      ['a', 1],
      ['b', 2],
      ['c', 1],
    ]);
    expect(checkSends(sent, 'u1', server, resolved)).toEqual({
      sent: 4,
      lost: 2,
      duplicated: 1,
      outOfOrder: 1,
      resolvedNotOnce: 2,
    });
  });
});
