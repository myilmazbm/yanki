import { createHash } from 'node:crypto';
import { expect, it } from 'vitest';
import { generateConversation, splitForLoaded } from '../src/messages.ts';

// The spike's numbers are only comparable between runs and machines if every run renders the
// same rows. This guards the generator against accidental non-determinism (Math.random, local
// time zone, locale-dependent formatting) and against losing the planned row mix.
it('generates the same conversation for a seed, with the planned row mix', () => {
  const digest = (seed: number): string =>
    createHash('sha256')
      .update(JSON.stringify(generateConversation(seed, 5_000).items))
      .digest('hex');
  expect(digest(42)).toBe(digest(42));
  expect(digest(42)).not.toBe(digest(43));

  const { items } = generateConversation(7, 20_000);
  const messages = items.filter((item) => item.kind === 'msg');
  expect(messages).toHaveLength(20_000);
  expect(messages.every((m, i) => m.seq === i + 1)).toBe(true);
  expect(new Set(items.map((item) => item.id)).size).toBe(items.length);
  expect(items.some((item) => item.kind === 'day')).toBe(true);
  const share = (predicate: (m: (typeof messages)[number]) => boolean): number =>
    messages.filter(predicate).length / messages.length;
  expect(share((m) => m.image !== null)).toBeGreaterThan(0.03);
  expect(share((m) => m.image !== null)).toBeLessThan(0.07);
  expect(share((m) => m.text.length > 400)).toBeGreaterThan(0.05);
  expect(share((m) => m.continuation)).toBeGreaterThan(0.1);

  const split = splitForLoaded(items, 600);
  expect(items.slice(split).filter((item) => item.kind === 'msg')).toHaveLength(600);
});
