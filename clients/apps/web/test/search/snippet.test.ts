// The search snippet without the format's marks (docs/protocol.md "Arama (M3, T10)", P20 (ek)):
// highlights stay on their words, a mark the window cut in half goes, text that only looks like
// a mark stays.
import { expect, test } from 'vitest';
import { SNIPPET_LENGTH, snippetPieces } from '../../src/features/search/snippet.ts';

const ID = '01890a5d-ac96-774b-bcce-b302099a8057';

/** The pieces as one string: a highlight in `[...]`, a mention as `@{id}`, everyone as `@{all}`. */
function shown(snippet: string, words: readonly string[] = []): string {
  const highlights = words.map((word) => {
    const start = snippet.indexOf(word);
    if (start < 0) throw new Error(`no ${word}`);
    return { start, end: start + word.length };
  });
  return snippetPieces(snippet, highlights)
    .map((piece) => {
      const text =
        piece.mention !== undefined
          ? `@{${piece.mention}}`
          : piece.everyone === true
            ? '@{all}'
            : piece.text;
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
  // In code or escaped: the source text.
  expect(shown(`\`<@${ID}>\` \\<@${ID}>`)).toBe(`<@${ID}> <@${ID}>`);
});

test('<@everyone> is the word for everyone (P20 (ha) 4); escaped or in code it is its source text', () => {
  expect(shown('<@everyone> lütfen yazın', ['yazın'])).toBe('@{all} lütfen [yazın]');
  expect(shown('`<@everyone>` ve \\<@everyone>')).toBe('<@everyone> ve <@everyone>');
  // A search for `everyone` highlights inside the token: the highlight takes the whole token.
  expect(shown('<@everyone> herkes', ['everyone'])).toBe('[@{all}] herkes');
  // An escaped token keeps its escape under a highlight: source text, never the word.
  expect(shown('a \\<@everyone> b', ['everyone'])).toBe('a <@[everyone]> b');
  // An escaped backslash before it leaves the token a real one.
  expect(shown('a \\\\<@everyone> b', ['everyone'])).toBe('a \\[@{all}] b');
  // Half a token at a cut edge goes, as a person's does.
  expect(shown(window('everyone> merhaba dostum', ' selam <@every'), ['selam'])).toBe(
    `…dostum${'x'.repeat(SNIPPET_LENGTH - 38)} [selam]`,
  );
});

test('text that only looks like a mark stays', () => {
  expect(shown('5 * 3 = 15 ve a_b_c', ['15'])).toBe('5 * 3 = [15] ve a_b_c');
  expect(shown('\\*yıldız\\* ve \\`tik', ['yıldız'])).toBe('*[yıldız]* ve `tik');
  // The same in a window, where cut halves go (and the cut end's last word goes to "…": each
  // window ends with a spare word).
  expect(shown(window('5 * 3 ve \\*\\*değil ', ' a_b son'), ['değil'])).toBe(
    `5 * 3 ve **[değil] ${'x'.repeat(SNIPPET_LENGTH - 27)} a_b…`,
  );
  expect(shown(window('evet:) tamam', ' <3 son'), ['tamam'])).toBe(
    `evet:) [tamam]${'x'.repeat(SNIPPET_LENGTH - 19)} <3…`,
  );
  // A whole body (shorter than a window) keeps a mark it never closed: so does the timeline.
  expect(shown('**yarım', ['yarım'])).toBe('**[yarım]');
});

test('a mark the window cut at its start or its end goes', () => {
  // A window starts 40 units before its first highlight (K9 box): none is nearer its start here.
  // Bold cut at the start (`*` of `**` left) and at the end (the opener without its closer).
  // (The word a cut start leaves goes too, and "…" marks the cut start. A first highlight further
  // in than 40 units means the window ends at the body's end: no word goes there, no "…".)
  expect(shown(window('*önemli** iş ', ' son **yarı'), ['yarı'])).toBe(
    `…iş ${'x'.repeat(SNIPPET_LENGTH - 24)} son [yarı]`,
  );
  expect(shown(window('** devam', 'bitti `kod son'), ['bitti'])).toBe(
    `…devam${'x'.repeat(SNIPPET_LENGTH - 22)}[bitti] kod son`,
  );
  // A link's tail at the start, a link cut in its address at the end.
  expect(
    shown(window('a metin](https://corp.example/a) ve', ' [rapor](https://co'), ['rapor']),
  ).toBe(`…metin ve${'x'.repeat(SNIPPET_LENGTH - 54)} [rapor]`);
  expect(shown(window('ample/a/b) ve', ' <https://corp.ex'), ['corp'])).toBe('…https://[corp].ex');
  // Half a mention token at either edge.
  expect(shown(window('b302099a8057> merhaba dostum', ' selam <@0189'), ['selam'])).toBe(
    `…dostum${'x'.repeat(SNIPPET_LENGTH - 41)} [selam]`,
  );
});

test('a window start that only looks like an address tail stays, and so does any start the body began at', () => {
  // A time or a section number before a `)`: no path in it, so not an address.
  expect(shown(window('saat 10:30) toplantı ', ' son'), ['son'])).toBe(
    `…10:30) toplantı ${'x'.repeat(SNIPPET_LENGTH - 25)} [son]`,
  );
  expect(shown(window('bkz 3.2) madde ', ' son'), ['son'])).toBe(
    `…3.2) madde ${'x'.repeat(SNIPPET_LENGTH - 19)} [son]`,
  );
  // A first highlight within 40 units: the window began where the body begins, nothing was cut.
  expect(shown(window('corp.example/a) gibi ', ' son'), ['gibi'])).toBe(
    `corp.example/a) [gibi] ${'x'.repeat(SNIPPET_LENGTH - 25)}…`,
  );
});

test('a cut window starts and ends at a word and says so with "…"; no mark is cut away', () => {
  // The pilot's case (P20 (gb)): 40 units before the first highlight fell inside "kayıtlara".
  const body = 'ıtlara bakalım. Elimizdeki bilgiye göre 4417 numaralı sevkiyat gecikti. ';
  expect(body.indexOf('4417')).toBe(40);
  const snippet = (body + 'Ayrıntılar yarın gelecek. '.repeat(10)).slice(0, SNIPPET_LENGTH);
  const text = shown(snippet, ['4417']);
  expect(text.startsWith('…bakalım. Elimizdeki bilgiye göre [4417] numaralı')).toBe(true);
  expect(text.endsWith(' yarın…') || text.endsWith(' gelecek.…')).toBe(true);
  // A highlight in the first word: the window began at the body's start; only the end is cut.
  expect(shown(window('önemli iş ', ' son'), ['önemli'])).toBe(
    `[önemli] iş ${'x'.repeat(SNIPPET_LENGTH - 14)}…`,
  );
  // A highlight in the last word, and text glued to a highlight, stay whole. A first highlight
  // more than 40 units in: the window was moved earlier to fill 200 units and ends where the body
  // ends, so its end is not cut and not marked.
  expect(shown(window('baş ', ' sevkiyat4417'), ['4417'])).toBe(
    `…${'x'.repeat(SNIPPET_LENGTH - 17)} sevkiyat[4417]`,
  );
  // A first highlight exactly 40 units in may stand before more of the body: its end reads as cut.
  expect(shown(window(`${'y'.repeat(30)} ${'z'.repeat(8)} mesaj `, ' son'), ['mesaj'])).toBe(
    `…${'z'.repeat(8)} [mesaj] ${'x'.repeat(SNIPPET_LENGTH - 50)}…`,
  );
  // A body shorter than a window is whole: nothing goes, no "…".
  expect(shown('kısa bir not', ['not'])).toBe('kısa bir [not]');
  // A surrogate pair at a cut edge goes with its word, whole.
  expect(shown(window('🎉ab cd ', ' son 🎉🎉'), ['son'])).toBe(
    `…cd ${'x'.repeat(SNIPPET_LENGTH - 17)} [son] 🎉🎉`,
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
