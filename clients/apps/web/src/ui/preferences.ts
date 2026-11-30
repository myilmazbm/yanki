/**
 * React access to the page's language and theme. Both live outside React (`@yanki/i18n/web`,
 * `@yanki/tokens/web`) so non-React code reads the same values; these hooks re-render on change.
 */
import { useSyncExternalStore } from 'react';
import { createFormatters, createTranslator } from '@yanki/i18n';
import type { Catalog, Formatters, Locale, MessageBundle, Translate } from '@yanki/i18n';
import { getLocale, getLocalePreference, subscribeLocale } from '@yanki/i18n/web';
import type { ThemeName, ThemePreference } from '@yanki/tokens';
import { getResolvedTheme, getThemePreference, subscribeTheme } from '@yanki/tokens/web';

export { setLocalePreference } from '@yanki/i18n/web';
export { setThemePreference } from '@yanki/tokens/web';

export function useLocale(): Locale {
  return useSyncExternalStore(subscribeLocale, getLocale);
}

/** The user's language choice (`system` or a locale), for the settings screen. */
export function useLocalePreference(): ReturnType<typeof getLocalePreference> {
  return useSyncExternalStore(subscribeLocale, getLocalePreference);
}

/** The translate function of a feature's messages in the current language. */
export function useT<C extends Catalog>(messages: MessageBundle<C>): Translate<C> {
  return createTranslator(messages, useLocale());
}

/** Number, date, time, relative time and list formatting in the current language. */
export function useFormatters(): Formatters {
  return createFormatters(useLocale());
}

export function useThemePreference(): ThemePreference {
  return useSyncExternalStore(subscribeTheme, getThemePreference);
}

/** The theme in effect (the system's when the preference is `system`). */
export function useResolvedTheme(): ThemeName {
  return useSyncExternalStore(subscribeTheme, getResolvedTheme);
}
