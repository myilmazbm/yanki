import { describe, expect, it } from 'vitest';
import fc from 'fast-check';
import { decodeSeqKey, encodeSeqKey } from '../src/encoding.js';

describe('seq key encoding', () => {
  // Message windows rely on string order of the key being numeric order of seq.
  it('round-trips and preserves order over the int64 range', () => {
    const int64 = fc.bigInt({ min: -(2n ** 63n), max: 2n ** 63n - 1n });
    fc.assert(
      fc.property(int64, int64, (a, b) => {
        const ka = encodeSeqKey(a);
        const kb = encodeSeqKey(b);
        expect(decodeSeqKey(ka)).toBe(a);
        expect(ka < kb).toBe(a < b);
      }),
    );
    expect(() => encodeSeqKey(2n ** 63n)).toThrow(RangeError);
  });
});
