/**
 * `@yanki/i18n`: typed message catalogs (Turkish is the source, English follows) over the
 * platform's `Intl` APIs. No external library, no DOM: the web, desktop and mobile apps share it.
 * Which `Intl` APIs each function needs, and the open point for React Native: `format.ts`.
 *
 * Entry points:
 * - `@yanki/i18n`: catalogs, translation, formatting and locale-aware text (this file);
 * - `@yanki/i18n/web`: the language of a browser page (user's choice or the browser's).
 *
 * How a feature uses it: `catalog.ts` (its files), then `createTranslator(bundle, locale)` or the
 * app's hook over it.
 */
export { catalogProblems, defineCatalog, defineMessages } from './catalog.js';
export type {
  ArgsOf,
  Catalog,
  Message,
  MessageBundle,
  ParamValue,
  ParamsOf,
  PluralMessage,
  Translate,
  TranslationOf,
} from './catalog.js';
export { createFormatters } from './format.js';
export type { DateStyle, FormatterOptions, Formatters, NumberStyle } from './format.js';
export { isLocale, locales, negotiateLocale, sourceLocale } from './locale.js';
export type { Locale, LocalePreference } from './locale.js';
export { foldForMatch, initials, nameCollator, sortByText, toLower, toUpper } from './text.js';
export { createTranslator } from './translate.js';
