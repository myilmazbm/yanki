import { createContext, use } from 'react';
import type { ReactNode } from 'react';
import type { Locale } from './locale.ts';

/**
 * Until @yanki/i18n is filled (m3-ui-kit), every feature keeps its texts in one place:
 * `i18n.tr.ts` (the source, which also defines the type) and `i18n.en.ts` (typed against it, so a
 * missing or extra key fails the typecheck). Components read them through {@link useMessages}.
 * Texts with values are functions, so their parameters are typed too.
 */
export interface Catalog<T> {
  readonly tr: T;
  readonly en: T;
}

const LocaleContext = createContext<Locale>('tr');

export function LocaleProvider({ locale, children }: { locale: Locale; children: ReactNode }) {
  return <LocaleContext value={locale}>{children}</LocaleContext>;
}

export function useLocale(): Locale {
  return use(LocaleContext);
}

/** The catalog of the current language. */
export function useMessages<T>(catalog: Catalog<T>): T {
  return catalog[use(LocaleContext)];
}
