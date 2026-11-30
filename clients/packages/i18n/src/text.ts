/**
 * Locale-aware text operations. Turkish has a dotted and a dotless i (`i`/`İ`, `ı`/`I`), so bare
 * `toUpperCase`, `toLowerCase`, `localeCompare` without a locale and the default `sort` give
 * wrong results for Turkish names. Use these instead.
 */
import type { Locale } from './locale.js';

export function toUpper(text: string, locale: Locale): string {
  return text.toLocaleUpperCase(locale);
}

export function toLower(text: string, locale: Locale): string {
  return text.toLocaleLowerCase(locale);
}

const collators = new Map<Locale, Intl.Collator>();

/** Collator for sorting names and titles: `Çağla` after `Can`, `İpek` after `Irmak` in Turkish. */
export function nameCollator(locale: Locale): Intl.Collator {
  let collator = collators.get(locale);
  if (collator === undefined) {
    collator = new Intl.Collator(locale, { numeric: true });
    collators.set(locale, collator);
  }
  return collator;
}

/** A sorted copy of `items` by the text `key` returns. */
export function sortByText<T>(items: readonly T[], key: (item: T) => string, locale: Locale): T[] {
  const collator = nameCollator(locale);
  return [...items].sort((a, b) => collator.compare(key(a), key(b)));
}

/**
 * Text folded for forgiving matching (people search): lower case for the locale, diacritics
 * removed and the dotless ı read as i, so `isik` finds `Işık` and `ismail` finds `İSMAİL`.
 */
export function foldForMatch(text: string, locale: Locale): string {
  return toLower(text, locale).normalize('NFD').replace(/\p{M}/gu, '').replace(/ı/g, 'i');
}

/** Up to two initials of a display name, upper-cased for the locale (`ilker şahin` → `İŞ`). */
export function initials(name: string, locale: Locale): string {
  const words = name
    .trim()
    .split(/\s+/u)
    .filter((word) => word.length > 0);
  const first = words[0];
  if (first === undefined) return '';
  const last = words.length > 1 ? words[words.length - 1] : undefined;
  const letter = (word: string): string => Array.from(word)[0] ?? '';
  return toUpper(letter(first) + (last === undefined ? '' : letter(last)), locale);
}
