import type { ArgsOf, Catalog, Message, MessageBundle, ParamValue, Translate } from './catalog.js';
import { createFormatters } from './format.js';
import type { Formatters } from './format.js';
import type { Locale } from './locale.js';

const placeholder = /\{(\w+)\}/g;

function interpolate(
  text: string,
  params: Readonly<Record<string, ParamValue>> | undefined,
  format: Formatters,
): string {
  if (params === undefined) return text;
  return text.replace(placeholder, (whole, name: string) => {
    const value = params[name];
    if (value === undefined) return whole;
    return typeof value === 'number' ? format.number(value) : value;
  });
}

function select(
  message: Message,
  params: Readonly<Record<string, ParamValue>> | undefined,
  format: Formatters,
): string {
  if (typeof message === 'string') return message;
  const count = params?.count;
  if (typeof count !== 'number') return message.other;
  if (count === 0 && message['=0'] !== undefined) return message['=0'];
  return message[format.plural(count)] ?? message.other;
}

const translators = new WeakMap<object, Map<Locale, unknown>>();

/**
 * The translate function of a bundle in a locale. The same function is returned for the same
 * bundle and locale, so it is safe as a dependency of memoised React code.
 */
export function createTranslator<C extends Catalog>(
  bundle: MessageBundle<C>,
  locale: Locale,
): Translate<C> {
  let byLocale = translators.get(bundle);
  if (byLocale === undefined) {
    byLocale = new Map();
    translators.set(bundle, byLocale);
  }
  const existing = byLocale.get(locale);
  if (existing !== undefined) return existing as Translate<C>;

  const format = createFormatters(locale);
  const catalog: Catalog = bundle[locale];
  const source: Catalog = bundle.tr;
  const translate = <K extends keyof C & string>(key: K, ...args: ArgsOf<C[K]>): string => {
    const params = args[0] as Readonly<Record<string, ParamValue>> | undefined;
    // A missing translation (only possible if types were bypassed) falls back to the source.
    const message = catalog[key] ?? source[key];
    if (message === undefined) return key;
    return interpolate(select(message, params, format), params, format);
  };
  byLocale.set(locale, translate);
  return translate;
}
