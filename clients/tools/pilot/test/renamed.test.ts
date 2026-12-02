// What changed under the rig with m3-web-fixes7 (P20 (gv)): a write queued for the connection
// ("Bağlantı gelince gönderilecek", "Bağlantı gelince silinecek") is neither done nor failed; a
// mention's hidden word and the jump target's word do not stop a seat from finding the message;
// two channels of different teams that share a name are told apart only by the team.
import { describe, expect, it } from 'vitest';
import { texts } from '../../../apps/web/e2e/flows/text.ts';
import {
  distinctMessages,
  findTitles,
  labelWithout,
  messagesContaining,
  rowTitle,
  shortError,
  withoutHidden,
  writeState,
} from '../src/match.ts';
import type { ShownMessage } from '../src/match.ts';
import { stateWords } from '../src/ui.ts';

describe("a write's row", () => {
  for (const locale of ['tr', 'en'] as const) {
    const t = texts(locale);
    const words = stateWords(t);
    it(`says queued, on its way, failed or settled (${locale})`, () => {
      expect(writeState(t.timeline('pendingOffline'), words)).toBe('queued');
      expect(writeState(`${t.timeline('deleted')}\n${t.timeline('deletingOffline')}`, words)).toBe(
        'queued',
      );
      expect(writeState(t.timeline('savingOffline'), words)).toBe('queued');
      expect(writeState(t.timeline('pending'), words)).toBe('on-its-way');
      expect(writeState(`${t.timeline('deleted')}\n${t.timeline('deleting')}`, words)).toBe(
        'on-its-way',
      );
      expect(writeState(t.timeline('failedReason', { reason: 'x' }), words)).toBe('failed');
      // A delete done and a send sent say nothing waits.
      expect(writeState(t.timeline('deleted'), words)).toBe('settled');
      expect(writeState(`${t.timeline('edited')} ${t.timeline('sent')}`, words)).toBe('settled');
    });
  }
});

describe('a message as a seat reads it', () => {
  const t = texts('tr');
  it('is found by its drawn text or by what a screen reader hears', () => {
    const spoken = `${t.timeline('mentionLabel')} @Arda Pilotoğlu yarın bakalım`;
    const body = withoutHidden(spoken, [`${t.timeline('mentionLabel')} `]);
    expect(body).toBe('@Arda Pilotoğlu yarın bakalım');
    const rows: ShownMessage[] = [{ label: 'Siz, 05:40', body, spoken, pane: 'timeline' }];
    expect(messagesContaining('@Arda Pilotoğlu yarın', rows)).toHaveLength(1);
    expect(messagesContaining('bahsetme: @Arda', rows)).toHaveLength(1);
    // The browser's innerText sets the visually hidden word on a line of its own.
    const split = `Plan:\n${t.timeline('mentionLabel')}\n@Arda Pilotoğlu yarın`;
    expect(withoutHidden(split, [`${t.timeline('mentionLabel')} `])).toBe(
      'Plan:\n@Arda Pilotoğlu yarın',
    );
  });

  it("counts the jump target's thread root once, its label marked only in the timeline", () => {
    const words = [texts('tr').timeline('jumpTarget'), texts('en').timeline('jumpTarget')];
    const marked = labelWithout(`Siz, 05:40, ${t.timeline('jumpTarget')}`, words);
    expect(marked).toBe('Siz, 05:40');
    const rows: ShownMessage[] = [
      { label: marked, body: 'tamam', pane: 'timeline', jumpTarget: true },
      { label: 'Siz, 05:40', body: 'tamam', pane: 'thread', root: true },
    ];
    expect(distinctMessages(messagesContaining('tamam', rows), rows)).toBe(1);
  });
});

describe('open, with channels named with their team', () => {
  const row = (line: string[], href: string) => ({ ...rowTitle(line), href });
  const rows = [
    row(['Genel · Operasyon', '09:12'], '/chat/a'),
    row(['Genel · Satış', '09:10'], '/chat/b'),
    row(['Proje grubu', '08:00'], '/chat/c'),
  ];

  it('opens neither by the shared bare name, and one by its title with the team', () => {
    const bare = findTitles(['Genel'], rows);
    expect([bare.tier, bare.matches.length]).toEqual(['exact', 2]);
    for (const words of [['Genel · Satış'], ['Genel', 'Satış'], ['genel / satış']])
      expect(findTitles(words, rows).matches.map((each) => each.href)).toEqual(['/chat/b']);
  });

  it('opens by the bare name where it is the only one', () => {
    const single = [row(['Duyurular · Operasyon'], '/chat/d'), ...rows.slice(2)];
    const found = findTitles(['Duyurular'], single);
    expect([found.tier, found.matches.map((each) => each.href)]).toEqual(['exact', ['/chat/d']]);
  });
});

describe("a failure's journal line", () => {
  it('keeps no message body from a locator or a strict-mode suggestion', () => {
    const body = 'Toplantı rapor taslak #3-14';
    const error = new Error(
      [
        `locator.click: Error: strict mode violation: getByRole('article', { description: '${body}' }) resolved to 2 elements:`,
        `    1) <article aria-labelledby="r1">${body}</article> aka getByText('${body}')`,
        'Call log:',
        `  - waiting for locator('article').filter({ hasText: '${body}' })`,
        `  - waiting for locator('internal:has-text="${body}"i')`,
      ].join('\n'),
    );
    const line = shortError(error);
    expect(line).not.toContain('Toplantı');
    expect(line).toContain('strict mode violation');
  });
});
