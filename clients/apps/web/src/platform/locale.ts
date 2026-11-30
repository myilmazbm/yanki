/** The languages the web app ships. Turkish is the source; English follows key for key. */
export type Locale = 'tr' | 'en';

export const LOCALES: readonly Locale[] = ['tr', 'en'];

/**
 * The first of the browser's preferred languages the app ships, else Turkish. The language setting
 * (m3-web-nav) overrides it.
 */
export function detectLocale(preferred: readonly string[]): Locale {
  for (const tag of preferred) {
    const language = tag.toLowerCase().split('-')[0];
    if (language === 'tr' || language === 'en') return language;
  }
  return 'tr';
}

/** BCP-47 tag sent to the server in `Hello.client.locale`. */
export function localeTag(locale: Locale): string {
  return locale === 'tr' ? 'tr-TR' : 'en-US';
}
