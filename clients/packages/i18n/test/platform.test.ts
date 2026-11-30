// A runtime without Intl.PluralRules, RelativeTimeFormat and ListFormat (Hermes, React Native)
// still translates plain messages: those formatters are created only when used. Own file, so no
// earlier test has already created them.
import { afterEach, expect, test } from 'vitest';
import { createTranslator, defineCatalog, defineMessages } from '../src/index.js';

const missing = ['PluralRules', 'RelativeTimeFormat', 'ListFormat'] as const;
const saved = missing.map((name) => Object.getOwnPropertyDescriptor(Intl, name));

afterEach(() => {
  missing.forEach((name, index) => {
    const descriptor = saved[index];
    if (descriptor !== undefined) Object.defineProperty(Intl, name, descriptor);
  });
});

test('plain messages and parameters need no PluralRules, RelativeTimeFormat or ListFormat', () => {
  for (const name of missing) {
    Object.defineProperty(Intl, name, {
      configurable: true,
      writable: true,
      value: function unavailable() {
        throw new Error(`Intl.${name} is not available`);
      },
    });
  }
  const tr = defineCatalog({ close: 'Kapat', typing: '{name} yazıyor', size: '{n} kişi' });
  const t = createTranslator(
    defineMessages(tr, { close: 'Close', typing: '{name} is typing', size: '{n} people' }),
    'tr',
  );
  expect(t('close')).toBe('Kapat');
  expect(t('typing', { name: 'Ayşe' })).toBe('Ayşe yazıyor');
  expect(t('size', { n: 1200 })).toBe('1.200 kişi');
});
