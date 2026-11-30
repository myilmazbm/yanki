/** Languages of the clients. Turkish is the source; English follows. */
export type Locale = 'tr' | 'en';

export const locales: readonly Locale[] = ['tr', 'en'];

export const sourceLocale: Locale = 'tr';

/** A user's language choice; `system` follows the browser or the operating system. */
export type LocalePreference = 'system' | Locale;

export function isLocale(value: unknown): value is Locale {
  return value === 'tr' || value === 'en';
}

/**
 * The first supported language in the user's preference list (BCP 47 tags, e.g.
 * `navigator.languages`), Turkish when none is supported.
 */
export function negotiateLocale(preferred: readonly string[]): Locale {
  for (const tag of preferred) {
    const language = tag.split('-')[0]?.toLowerCase();
    if (isLocale(language)) return language;
  }
  return sourceLocale;
}
