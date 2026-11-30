import { describe, expect, test } from 'vitest';
import {
  catalogProblems,
  createFormatters,
  createTranslator,
  defineCatalog,
  defineMessages,
  foldForMatch,
  initials,
  negotiateLocale,
  sortByText,
  toUpper,
} from '../src/index.js';
import type { TranslationOf } from '../src/index.js';

const tr = defineCatalog({
  close: 'Kapat',
  typing: '{name} yazıyor',
  unread: { '=0': 'Okunmamış mesaj yok', other: '{count} okunmamış mesaj' },
});
const en = {
  close: 'Close',
  typing: '{name} is typing',
  unread: {
    '=0': 'No unread messages',
    one: '{count} unread message',
    other: '{count} unread messages',
  },
} satisfies TranslationOf<typeof tr>;
const messages = defineMessages(tr, en);

describe('translate', () => {
  test('params, plurals and locale number formatting', () => {
    const t = createTranslator(messages, 'tr');
    expect(t('close')).toBe('Kapat');
    expect(t('typing', { name: 'Ayşe' })).toBe('Ayşe yazıyor');
    expect(t('unread', { count: 0 })).toBe('Okunmamış mesaj yok');
    expect(t('unread', { count: 1234 })).toBe('1.234 okunmamış mesaj');
    const e = createTranslator(messages, 'en');
    expect(e('unread', { count: 1 })).toBe('1 unread message');
    expect(e('unread', { count: 1234 })).toBe('1,234 unread messages');
  });

  test('types: keys and parameters come from the Turkish catalog', () => {
    const t = createTranslator(messages, 'tr');
    // @ts-expect-error unknown key
    t('missing');
    // @ts-expect-error a message with a placeholder needs its parameter
    t('typing');
    // @ts-expect-error a plural message needs count
    t('unread', {});
    // @ts-expect-error the English file must have every key
    const incomplete: TranslationOf<typeof tr> = { close: 'Close', typing: '{name}' };
    expect(incomplete).toBeDefined();
  });

  test('catalogProblems finds placeholder and key drift', () => {
    expect(catalogProblems(tr, en)).toEqual([]);
    expect(catalogProblems(tr, { ...en, typing: '{user} is typing', extra: 'x' })).toEqual([
      'typing: placeholders {name} vs {user}',
      'extra key: extra',
    ]);
  });
});

describe('Turkish text', () => {
  test('casing uses the dotted and dotless i', () => {
    expect(toUpper('istanbul ılık', 'tr')).toBe('İSTANBUL ILIK');
    expect(toUpper('istanbul', 'en')).toBe('ISTANBUL');
    expect(initials('ilker şahin', 'tr')).toBe('İŞ');
  });

  test('names sort in Turkish alphabetical order', () => {
    const names = ['Zeynep', 'Çağla', 'Can', 'İpek', 'Irmak', 'Ömer', 'Oya', 'Şule', 'Sevgi'];
    expect(sortByText(names, (n) => n, 'tr')).toEqual([
      'Can',
      'Çağla',
      'Irmak',
      'İpek',
      'Oya',
      'Ömer',
      'Sevgi',
      'Şule',
      'Zeynep',
    ]);
  });

  test('matching folds case and diacritics', () => {
    expect(foldForMatch('IŞIK', 'tr')).toBe('isik');
    expect(foldForMatch('İSMAİL Çelik', 'tr')).toBe('ismail celik');
    expect(foldForMatch('İsmail', 'en')).toBe('ismail');
  });
});

describe('formatting', () => {
  const now = Date.UTC(2026, 10, 30, 12, 0, 0);
  test('relative time, lists, dates', () => {
    const f = createFormatters('tr', { timeZone: 'UTC' });
    expect(f.relativeTime(now - 10_000, now)).toBe('şimdi');
    expect(f.relativeTime(now - 3 * 60_000, now)).toBe('3 dakika önce');
    expect(f.relativeTime(now - 24 * 3_600_000, now)).toBe('dün');
    // Days are calendar days: Monday 23:00 read on Wednesday 05:00 (30 hours) is the day before
    // yesterday (CLDR's Turkish word for -2 days), not "dün".
    const wednesday5 = Date.UTC(2026, 11, 2, 5, 0, 0);
    expect(f.relativeTime(wednesday5 - 30 * 3_600_000, wednesday5)).toBe('evvelsi gün');
    expect(f.list(['Ali', 'Ayşe', 'Can'])).toBe('Ali, Ayşe ve Can');
    expect(f.date(now, 'dayMonth')).toBe('30 Kasım');
    expect(f.time(now)).toBe('12:00');
    expect(createFormatters('en', { timeZone: 'UTC' }).relativeTime(now + 2 * 3_600_000, now)).toBe(
      'in 2 hours',
    );
  });

  test('locale negotiation falls back to Turkish', () => {
    expect(negotiateLocale(['de-DE', 'en-GB'])).toBe('en');
    expect(negotiateLocale(['tr-TR', 'en'])).toBe('tr');
    expect(negotiateLocale(['de'])).toBe('tr');
  });
});
