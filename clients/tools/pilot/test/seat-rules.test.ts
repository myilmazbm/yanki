// The seat's rules from the second agent session (2026-12-02): a seat follows the page's language
// and its sign-out guard holds in both, click finds the timeline's button for the newest messages
// under any of its names and says why when it finds nothing, a copied link is printed whole and
// only when it is the pilot's own address, and wait is bounded.
import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import { texts } from '../../../apps/web/e2e/flows/text.ts';
import {
  activatesControl,
  clickMiss,
  familyPattern,
  fullNamesAsk,
  isLonePick,
  lonePickAsk,
  namedAs,
  ownAddress,
  pageLocale,
  pickAsk,
  pickWord,
  sameControl,
  singleWordNames,
  teamPick,
  waitSeconds,
} from '../src/match.ts';
import { SEAT_COMMANDS } from '../src/seat.ts';

const both = [texts('tr'), texts('en')];

describe('the page language', () => {
  it('follows what <html lang> states, and only the two languages the app has', () => {
    expect(pageLocale('en')).toBe('en');
    expect(pageLocale('en-US')).toBe('en');
    expect(pageLocale('TR-tr')).toBe('tr');
    for (const other of [null, undefined, '', 'de', 'english'])
      expect(pageLocale(other)).toBe(null);
  });

  it('refuses a sign-out in either language, wherever the app offers it', () => {
    const signOut = both.flatMap((t) => [t.settings('signOut'), t.shell('signOut')]);
    expect(namedAs(['Oturumu kapat'], signOut)).toBe(true);
    expect(namedAs(['', '  SIGN   OUT '], signOut)).toBe(true);
    // A text that only contains the words is not the button.
    expect(namedAs([texts('tr').settings('signOutHint')], signOut)).toBe(false);
    // press checks every key that activates the focused control: a menu item takes Shift+Enter.
    for (const key of ['Enter', 'Shift+Enter', 'Space']) expect(activatesControl(key)).toBe(true);
    for (const key of ['Escape', 'Tab', 'ArrowDown']) expect(activatesControl(key)).toBe(false);
  });
});

describe("the timeline's button for the newest messages", () => {
  const family = both.flatMap((t) => [
    t.timeline('newMessagesButton', { count: 0 }),
    t.timeline('newMessagesButton', { count: 1 }),
    t.timeline('newMessagesButton', { count: 2 }),
    t.timeline('newMessagesUnknown'),
    t.timeline('jumpToLatest'),
  ]);

  it('is found under any of its names, whatever the count', () => {
    for (const name of [
      'En yeni mesajlara git',
      '3 yeni mesaj',
      'Yeni mesajlar var',
      'go to the newest messages',
    ])
      expect(sameControl(name, family)).toBe(true);
    expect(familyPattern(family).test('Yeni mesajlar var')).toBe(true);
    expect(sameControl('12 new messages', family)).toBe(true);
    const pattern = familyPattern(family);
    expect(pattern.test('7 yeni mesaj')).toBe(true);
    expect(pattern.test('En yeni mesajlara git')).toBe(true);
    // Not another control that shares words, and not a part of the name.
    expect(sameControl('yeni mesaj', family)).toBe(false);
    expect(pattern.test('Genel 4 okunmamış mesaj')).toBe(false);
  });

  it('when nothing is found, the answer gives the reason the screen gives', () => {
    const base = { name: 'X', hidden: 0, rowAction: false, newest: null };
    expect(
      clickMiss({
        ...base,
        name: 'En yeni mesajlara git',
        newest: ['En yeni mesajlara git', '3 yeni mesaj'],
      }),
    ).toContain('scrolled away from its newest messages');
    expect(clickMiss({ ...base, rowAction: true })).toContain('use react, thread, menu');
    expect(clickMiss({ ...base, hidden: 2 })).toContain('hidden');
    expect(clickMiss(base)).not.toContain('use react');
  });
});

describe('a copied link', () => {
  const origin = 'http://127.0.0.1:5123';

  it('is printed whole, as the product copied it', () => {
    const link = `${origin}/chat/0190-a?seq=13&message=0190-b`;
    expect(ownAddress(link, origin)).toBe(link);
  });

  it('is printed only when it is an address of the pilot server', () => {
    for (const text of [
      'http://127.0.0.1:5124/chat/a',
      'http://127.0.0.1:5123.example/chat/a',
      'http://someone:secret@127.0.0.1:5123/chat/a',
      'chat/a',
      'not an address',
    ])
      expect(ownAddress(text, origin)).toBe(null);
    expect(ownAddress(` ${origin}/chat/a\n`, origin)).toBe(`${origin}/chat/a`);
  });
});

describe('wait', () => {
  it('takes a whole number of seconds from 1 to 60', () => {
    expect(waitSeconds('30')).toBe(30);
    expect(waitSeconds('60')).toBe(60);
    for (const given of [undefined, '', '0', '61', '600', '1.5', '-5', '30s'])
      expect(waitSeconds(given)).toBe(null);
  });
});

/**
 * The words a shell drops: a # that starts a word outside quotes begins a comment (Git Bash and
 * PowerShell alike), so `click "Katıl" #2` reaches the seat as `click "Katıl"`.
 */
function commentedOut(command: string): boolean {
  let quote: string | null = null;
  for (let index = 0; index < command.length; index += 1) {
    const char = command[index];
    if (quote !== null) {
      if (char === quote) quote = null;
    } else if (char === '"' || char === "'") quote = char;
    else if (char === '#' && (index === 0 || /\s/.test(command[index - 1] ?? ''))) return true;
  }
  return false;
}

describe('a pick among several ("#n")', () => {
  it('is shown quoted in every answer that asks for one, with the reason', () => {
    expect(pickWord(2)).toBe('"#2"');
    const ask = pickAsk('click "Katıl" button');
    expect(ask).toContain('click "Katıl" button "#n"');
    expect(ask).toContain('comment');
    expect(commentedOut(ask)).toBe(false);
    for (const line of SEAT_COMMANDS) expect(commentedOut(line), line).toBe(false);
  });

  it("of a team is shown inside the team name's quotes, the form add-people takes", () => {
    expect(teamPick('Satış O3', 2)).toBe('"Satış O3 #2"');
    expect(commentedOut(`add-people ${teamPick('Satış O3', 2)} "Ad Soyad"`)).toBe(false);
    // `add-people "Satış O3" "#2" "Ad Soyad"`: the number as a word of its own is refused with the form.
    expect(isLonePick('#2')).toBe(true);
    expect(isLonePick('Ad Soyad')).toBe(false);
    expect(lonePickAsk('add-people', 'Satış O3', '#2')).toContain('add-people "Satış O3 #2"');
  });

  it('is taught quoted in AGENT.md', () => {
    const agent = readFileSync(new URL('../AGENT.md', import.meta.url), 'utf8');
    // The code spans of the text, the fenced block left out.
    const spans = [...agent.replace(/```[\s\S]*?```/g, '').matchAll(/`([^`]+)`/g)].map(
      (match) => match[1] ?? '',
    );
    expect(spans.some((span) => span.includes('"#2"'))).toBe(true);
    for (const span of spans) expect(commentedOut(span), span).toBe(false);
    expect(commentedOut('open Genel #2')).toBe(true);
  });
});

describe('names of people', () => {
  it('refuses a single word where a full name belongs, and says to quote each name', () => {
    // `add-people "Satış O3" Tuğba Pilotoğlu Ozan Pilotoğlu`, as the shell hands it over.
    expect(singleWordNames(['Tuğba', 'Pilotoğlu', 'Ozan', 'Pilotoğlu'])).toEqual([
      'Tuğba',
      'Pilotoğlu',
      'Ozan',
      'Pilotoğlu',
    ]);
    expect(singleWordNames(['Tuğba Pilotoğlu', ' Ozan  Pilotoğlu '])).toEqual([]);
    expect(singleWordNames(['Tuğba Pilotoğlu', 'Ozan'])).toEqual(['Ozan']);
    const ask = fullNamesAsk('add-people "<team name>" "Ad Soyad" "Ad Soyad"', ['Ozan']);
    expect(ask).toContain('"Ozan" is a single word');
    expect(ask).toContain('nothing was done');
    expect(ask).toContain('in its own quotes');
  });
});
