// The seat's matching rules: the first agent session (2026-12-02) was sent to the wrong chat and
// the wrong message by matches over previews and silent first picks; these pin the rules.
import { describe, expect, it } from 'vitest';
import {
  distinctMessages,
  expectedText,
  findTitles,
  holdsText,
  matchTitles,
  messagesContaining,
  namePatterns,
  pieces,
  rowTitle,
  splitPick,
} from '../src/match.ts';
import type { ShownMessage } from '../src/match.ts';

const row = (line: string[], href: string) => ({ ...rowTitle(line), href });

describe('open matches titles only', () => {
  const rows = [
    // The newest row's preview names the chat that is meant: it must not be picked.
    row(['Genel', '05:36'], '/chat/a'),
    row(['Cem Pilotoğlu', '05:30'], '/chat/b'),
    row(['Körfez Market O1', 'Dün'], '/chat/c'),
    row(['sevkiyat-O1 (yeni)'], '/chat/d'),
  ];

  it('never matches the preview, the time or a count', () => {
    expect(rowTitle(['Genel', '05:36']).title).toBe('Genel');
    // The English list's time of today, with the narrow no-break space Intl puts before AM.
    expect(rowTitle(['Genel', '7:25 AM']).title).toBe('Genel');
    expect(matchTitles('05:36', rows).matches).toEqual([]);
    expect(matchTitles('Cem Pilotoğlu', rows).matches.map((each) => each.href)).toEqual([
      '/chat/b',
    ]);
  });

  it('prefers an exact title over one that contains it, Turkish case folded', () => {
    const more = [...rows, row(['Körfez Market O1 Satış', 'Pazartesi'], '/chat/e')];
    const exact = matchTitles('KÖRFEZ market o1', more);
    expect(exact.tier).toBe('exact');
    expect(exact.matches.map((each) => each.href)).toEqual(['/chat/c']);
    const partial = matchTitles('market', more);
    expect(partial.tier).toBe('partial');
    expect(partial.matches).toHaveLength(2);
    // Characters a pattern would read specially are text.
    expect(matchTitles('(yeni)', rows).matches.map((each) => each.href)).toEqual(['/chat/d']);
    expect(matchTitles('İSTANBUL', [row(['istanbul'], '/chat/f')]).matches).toHaveLength(1);
  });

  it('returns every row of a repeated title, in the form beside a team too', () => {
    const generals = [
      row(['Genel', '05:36'], '/chat/a'),
      row(['Genel', '·', 'Operasyon O1', '05:40'], '/chat/g'),
      row(['Genel · Ada Lojistik O1', 'Dün'], '/chat/h'),
    ];
    expect(generals[1]?.title).toBe('Genel · Operasyon O1');
    expect(matchTitles('Genel', generals).matches).toHaveLength(3);
    expect(matchTitles('genel · operasyon o1', generals).matches.map((each) => each.href)).toEqual([
      '/chat/g',
    ]);
    expect(
      matchTitles('Genel / Ada Lojistik O1', generals).matches.map((each) => each.href),
    ).toEqual(['/chat/h']);
  });

  it('takes a trailing #n as the pick, alone or inside the last word', () => {
    expect(splitPick(['Genel', '#2'])).toEqual({ words: ['Genel'], pick: 2 });
    expect(splitPick(['Operasyon O1 #3'])).toEqual({ words: ['Operasyon O1'], pick: 3 });
    expect(splitPick(['Kanal#5'])).toEqual({ words: ['Kanal#5'], pick: null });
  });

  it('reads a trailing #n as part of a title first, as a pick only when no title is that', () => {
    const sprints = [row(['Sprint #1'], '/chat/s1'), row(['Sprint #2'], '/chat/s2')];
    const named = findTitles(['Sprint #2'], sprints);
    expect([named.pick, named.matches.map((each) => each.href)]).toEqual([null, ['/chat/s2']]);
    const picked = findTitles(['Sprint', '#2'], [row(['Sprint A'], '/a'), row(['Sprint B'], '/b')]);
    expect([picked.fragment, picked.pick, picked.matches.length]).toEqual(['Sprint', 2, 2]);
  });
});

describe('click finds a name whose count moved', () => {
  it('matches the whole name, then any count, then a part', () => {
    const [whole, counted, part] = namePatterns('Genel 4 okunmamış mesaj');
    expect(whole?.test('Genel 4 okunmamış mesaj')).toBe(true);
    expect(whole?.test('Genel 9 okunmamış mesaj')).toBe(false);
    expect(counted?.test('Genel 9 okunmamış mesaj')).toBe(true);
    expect(counted?.test('Genel kanalının ayrıntıları')).toBe(false);
    expect(part?.test('Ada Genel 4 okunmamış mesaj')).toBe(true);
    expect(namePatterns('Kaydet (taslak)')[0]?.test('kaydet (taslak)')).toBe(true);
    // Digits inside a word are part of the name, not a count.
    expect(namePatterns('Operasyon O1').some((each) => each.test('Operasyon O2'))).toBe(false);
  });
});

describe('message commands', () => {
  const shown: ShownMessage[] = [
    { label: 'Ozan Pilotoğlu, 05:36', body: 'Açık faturaları kim takip ediyor?', pane: 'timeline' },
    { label: 'Siz, 05:37', body: 'Açık faturaları ben alırım.', pane: 'timeline' },
    { label: 'Ozan Pilotoğlu, 05:38', body: 'Teşekkürler', pane: 'timeline' },
  ];

  it('match the text, never the sender or the time', () => {
    expect(messagesContaining('Ozan', shown)).toEqual([]);
    expect(messagesContaining('05:36', shown)).toEqual([]);
    expect(messagesContaining('açık  FATURALARI', shown)).toHaveLength(2);
  });

  it('count a thread root shown in both panes once, and two alike messages twice', () => {
    const alike: ShownMessage[] = [
      { label: 'Siz, 05:40', body: 'tamam', pane: 'timeline' },
      { label: 'Siz, 05:40', body: 'tamam', pane: 'timeline' },
      { label: 'Siz, 05:40', body: 'tamam', pane: 'thread', root: true },
    ];
    expect(distinctMessages(messagesContaining('tamam', alike), alike)).toBe(2);
  });
});

describe('write', () => {
  it('splits mentions and new lines, and checks the field holds it all', () => {
    const list = pieces('Bakım duyurusu:\\nBugün 15:00 @[Arda Pilotoğlu] lütfen\nbakın');
    expect(list.map((piece) => piece.kind)).toEqual([
      'text',
      'break',
      'text',
      'mention',
      'text',
      'break',
      'text',
    ]);
    const expected = expectedText(list);
    expect(expected).toBe('Bakım duyurusu:\nBugün 15:00 @Arda Pilotoğlu lütfen\nbakın');
    // The picked mention brings its own space; that is the same text.
    expect(holdsText('Bakım duyurusu:\nBugün 15:00 @Arda Pilotoğlu  lütfen\nbakın', expected)).toBe(
      true,
    );
    // A text cut short is not.
    expect(holdsText('Bakım duyurusu:\nBugün 15:00 @Arda', expected)).toBe(false);
  });
});
