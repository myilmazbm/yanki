// The search snippet without the format's marks (docs/protocol.md "Arama (M3, T10)", P20 (ek)):
// highlights stay on their words, a mark the window cut in half goes, text that only looks like
// a mark stays.
import { expect, test } from 'vitest';
import { SNIPPET_LENGTH, snippetPieces } from '../../src/features/search/snippet.ts';

const ID = '01890a5d-ac96-774b-bcce-b302099a8057';

/** The pieces as one string: a highlight in `[...]`, a mention as `@{id}`. */
function shown(snippet: string, words: readonly string[] = []): string {
  const highlights = words.map((word) => {
    const start = snippet.indexOf(word);
    if (start < 0) throw new Error(`no ${word}`);
    return { start, end: start + word.length };
  });
  return snippetPieces(snippet, highlights)
    .map((piece) => {
      const text = piece.mention === undefined ? piece.text : `@{${piece.mention}}`;
      return piece.highlight ? `[${text}]` : text;
    })
    .join('');
}

/** A window of exactly the snippet length: `head` at its start, `tail` at its end. */
function window(head: string, tail: string): string {
  return head + 'x'.repeat(SNIPPET_LENGTH - head.length - tail.length) + tail;
}

test('a highlight inside bold, italic, struck and code text stays on its word', () => {
  expect(shown('çok **önemli** bir not', ['önemli'])).toBe('çok [önemli] bir not');
  expect(shown('_eğik_ ve ~~eski~~ ve `kod`', ['eğik', 'eski', 'kod'])).toBe(
    '[eğik] ve [eski] ve [kod]',
  );
  // A highlight over a word with a mark inside it keeps the whole word.
  expect(shown('ön**em**li iş', ['ön**em**li'])).toBe('[önemli] iş');
});

test('quote and list marks go; blocks stay lines', () => {
  expect(shown('> alıntı satırı\n- madde bir\n- madde iki', ['madde iki'])).toBe(
    'alıntı satırı\nmadde bir\n[madde iki]',
  );
  expect(shown('1. birinci\n2. ikinci', ['ikinci'])).toBe('birinci\n[ikinci]');
});

test('a link shows its text, never its address; a highlight in the address goes with it', () => {
  expect(shown('bkz [rapor özeti](https://corp.example/rapor) sonra', ['rapor'])).toBe(
    'bkz [rapor] özeti sonra',
  );
  expect(shown('[metin](https://corp.example/rapor) sonra', ['sonra', 'rapor)'])).toBe(
    'metin [sonra]',
  );
  // An autolink and a bare address are their address.
  expect(shown('<https://corp.example/a> ve https://corp.example/b', ['ve'])).toBe(
    'https://corp.example/a [ve] https://corp.example/b',
  );
});

test('a complete mention token is a mention; a highlighted one too', () => {
  expect(shown(`selam <@${ID}> nasılsın`, ['nasılsın'])).toBe(`selam @{${ID}} [nasılsın]`);
  expect(shown(`<@${ID}>`, [`<@${ID}>`])).toBe(`[@{${ID}}]`);
  // In code, escaped, or for everyone: the source text.
  expect(shown(`\`<@${ID}>\` \\<@${ID}> <@everyone>`)).toBe(`<@${ID}> <@${ID}> <@everyone>`);
});

test('text that only looks like a mark stays', () => {
  expect(shown('5 * 3 = 15 ve a_b_c', ['15'])).toBe('5 * 3 = [15] ve a_b_c');
  expect(shown('\\*yıldız\\* ve \\`tik', ['yıldız'])).toBe('*[yıldız]* ve `tik');
  // The same in a window, where cut halves go.
  expect(shown(window('5 * 3 ve \\*\\*değil ', ' a_b'), ['değil'])).toBe(
    `5 * 3 ve **[değil] ${'x'.repeat(SNIPPET_LENGTH - 23)} a_b`,
  );
  expect(shown(window('evet:) tamam', ' <3'), ['tamam'])).toBe(
    `evet:) [tamam]${'x'.repeat(SNIPPET_LENGTH - 15)} <3`,
  );
  // A whole body (shorter than a window) keeps a mark it never closed: so does the timeline.
  expect(shown('**yarım', ['yarım'])).toBe('**[yarım]');
});

test('a mark the window cut at its start or its end goes', () => {
  // A window starts 40 units before its first highlight (K9 box): none is nearer its start here.
  // Bold cut at the start (`*` of `**` left) and at the end (the opener without its closer).
  expect(shown(window('*önemli** iş ', ' son **yarı'), ['yarı'])).toBe(
    `önemli iş ${'x'.repeat(SNIPPET_LENGTH - 24)} son [yarı]`,
  );
  expect(shown(window('** devam', 'bitti `kod'), ['bitti'])).toBe(
    `devam${'x'.repeat(SNIPPET_LENGTH - 18)}[bitti] kod`,
  );
  // A link's tail at the start, a link cut in its address at the end.
  expect(shown(window('metin](https://corp.example/a) ve', ' [rapor](https://co'), ['rapor'])).toBe(
    `metin ve${'x'.repeat(SNIPPET_LENGTH - 52)} [rapor]`,
  );
  expect(shown(window('ample/a/b) ve', ' <https://corp.ex'), ['corp'])).toBe(
    `ve${'x'.repeat(SNIPPET_LENGTH - 30)} https://[corp].ex`,
  );
  // Half a mention token at either edge.
  expect(shown(window('b302099a8057> merhaba', ' selam <@0189'), ['selam'])).toBe(
    `merhaba${'x'.repeat(SNIPPET_LENGTH - 34)} [selam]`,
  );
});

test('a window start that only looks like an address tail stays, and so does any start the body began at', () => {
  // A time or a section number before a `)`: no path in it, so not an address.
  expect(shown(window('10:30) toplantı ', ' son'), ['son'])).toBe(
    `10:30) toplantı ${'x'.repeat(SNIPPET_LENGTH - 20)} [son]`,
  );
  expect(shown(window('3.2) madde ', ' son'), ['son'])).toBe(
    `3.2) madde ${'x'.repeat(SNIPPET_LENGTH - 15)} [son]`,
  );
  // A first highlight within 40 units: the window began where the body begins, nothing was cut.
  expect(shown(window('corp.example/a) gibi ', ' son'), ['gibi'])).toBe(
    `corp.example/a) [gibi] ${'x'.repeat(SNIPPET_LENGTH - 25)} son`,
  );
});

test('offsets are UTF-16 units: a highlight after an astral character and a surrogate pair stay whole', () => {
  expect(shown('🎉 **parti** 🎉 sonu', ['parti', 'sonu'])).toBe('🎉 [parti] 🎉 [sonu]');
  // A range that would split a pair takes the whole character.
  expect(
    snippetPieces('a🎉b', [{ start: 2, end: 3 }]).map((piece) => [piece.text, piece.highlight]),
  ).toEqual([
    ['a', false],
    ['🎉', true],
    ['b', false],
  ]);
});
