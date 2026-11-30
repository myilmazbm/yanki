import { describe, expect, it } from 'vitest';
import { foldName } from '../src/index.js';

/**
 * The directory folding normalises to NFC first ("Kullanıcı dizini", "Katlama"): the same
 * decomposed cases as the server's `Name_folding_follows_the_protocol` and its lone-surrogate test.
 */
describe('name folding of decomposed text', () => {
  it.each([
    ['C\u0327ag\u0306la', 'cagla'],
    ['c\u0327', 'c'],
    ['S\u0327EN', 'sen'],
    ['I\u0307stanbul', 'istanbul'],
    ['O\u0308zgu\u0308r', 'ozgur'],
    ['e\u0301', '\u00e9'],
    ['\u212b', '\u00e5'],
  ])('folds %j', (text, folded) => {
    expect(foldName(text)).toBe(folded);
  });

  it('keeps a lone surrogate and normalises the text around it', () => {
    expect(foldName('\ud800c\u0327')).toBe('\ud800c');
    expect(foldName('S\u0327\udc00I\u0307')).toBe('s\udc00i');
  });
});
