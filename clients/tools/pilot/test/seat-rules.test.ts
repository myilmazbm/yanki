// The seat's rules from the second agent session (2026-12-02): a seat follows the page's language
// and its sign-out guard holds in both, click finds the timeline's button for the newest messages
// under any of its names and says why when it finds nothing, a copied link is printed whole and
// only when it is the pilot's own address, and wait is bounded.
import { describe, expect, it } from 'vitest';
import { texts } from '../../../apps/web/e2e/flows/text.ts';
import {
  activatesControl,
  clickMiss,
  familyPattern,
  namedAs,
  ownAddress,
  pageLocale,
  sameControl,
  waitSeconds,
} from '../src/match.ts';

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
