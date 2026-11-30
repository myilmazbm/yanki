/**
 * Message catalogs and their types.
 *
 * A feature keeps two files beside its code:
 *
 * ```ts
 * // features/sidebar/i18n.tr.ts: the source
 * import { defineCatalog } from '@yanki/i18n';
 * export default defineCatalog({
 *   title: 'Sohbet',
 *   unread: { other: '{count} okunmamış mesaj' },
 *   typing: '{name} yazıyor',
 * });
 *
 * // features/sidebar/i18n.en.ts: follows the source key for key
 * import type { TranslationOf } from '@yanki/i18n';
 * import type tr from './i18n.tr';
 * export default {
 *   title: 'Chat',
 *   unread: { one: '{count} unread message', other: '{count} unread messages' },
 *   typing: '{name} is typing',
 * } satisfies TranslationOf<typeof tr>;
 * ```
 *
 * and binds them once: `export const messages = defineMessages(tr, en)`. A key missing from the
 * English file, or one the Turkish file does not have, fails typecheck. Placeholders are `{name}`;
 * a plural message is an object of CLDR categories (`other` required, `=0` for exactly zero) and
 * takes `count`. The parameters of `t(key, params)` are typed from the Turkish text.
 */

/** Message with plural forms, chosen by `Intl.PluralRules` from the `count` parameter. */
export interface PluralMessage {
  readonly '=0'?: string;
  readonly zero?: string;
  readonly one?: string;
  readonly two?: string;
  readonly few?: string;
  readonly many?: string;
  readonly other: string;
}

export type Message = string | PluralMessage;

export type Catalog = Readonly<Record<string, Message>>;

/** The shape another language must have: every key of the source, strings stay strings. */
export type TranslationOf<C extends Catalog> = {
  readonly [K in keyof C]: C[K] extends string ? string : PluralMessage;
};

/** Both languages of one feature. Turkish is the source. */
export interface MessageBundle<C extends Catalog> {
  readonly tr: C;
  readonly en: TranslationOf<C>;
}

/** Keeps the literal texts of the source catalog, so placeholders type the parameters. */
export function defineCatalog<const C extends Catalog>(catalog: C): C {
  return catalog;
}

export function defineMessages<C extends Catalog>(tr: C, en: TranslationOf<C>): MessageBundle<C> {
  return { tr, en };
}

type PlaceholderNames<S> = S extends `${string}{${infer Name}}${infer Rest}`
  ? Name | PlaceholderNames<Rest>
  : never;

type PluralPlaceholders<M> = { [F in keyof M]-?: PlaceholderNames<M[F]> }[keyof M];

/** A value a placeholder accepts; numbers are formatted for the locale. */
export type ParamValue = string | number;

/** Parameters of one message. */
export type ParamsOf<M> = M extends string
  ? Readonly<Record<PlaceholderNames<M>, ParamValue>>
  : { readonly count: number } & Readonly<
      Record<Exclude<PluralPlaceholders<M>, 'count'>, ParamValue>
    >;

/** No argument for a message without placeholders, one params object otherwise. */
export type ArgsOf<M> = M extends string
  ? [PlaceholderNames<M>] extends [never]
    ? []
    : [params: ParamsOf<M>]
  : [params: ParamsOf<M>];

/** The translate function of one catalog. */
export type Translate<C extends Catalog> = <K extends keyof C & string>(
  key: K,
  ...args: ArgsOf<C[K]>
) => string;

const placeholderPattern = /\{(\w+)\}/g;

function placeholdersOf(message: Message): string[] {
  const texts = typeof message === 'string' ? [message] : Object.values(message);
  const names = new Set<string>();
  for (const text of texts) {
    if (typeof text !== 'string') continue;
    for (const match of text.matchAll(placeholderPattern)) if (match[1]) names.add(match[1]);
  }
  return [...names].sort();
}

/**
 * Problems between a source catalog and a translation that types cannot see: keys on one side
 * only (when the files were not type-checked together) and placeholders that differ. Empty when
 * the pair is consistent. For tests.
 */
export function catalogProblems(source: Catalog, translation: Catalog): string[] {
  const problems: string[] = [];
  for (const key of Object.keys(source)) {
    const translated = translation[key];
    const original = source[key];
    if (original === undefined) continue;
    if (translated === undefined) {
      problems.push(`missing key: ${key}`);
      continue;
    }
    if (typeof original !== typeof translated) {
      problems.push(`${key}: plural in one language only`);
      continue;
    }
    const expected = placeholdersOf(original).join(',');
    const actual = placeholdersOf(translated).join(',');
    if (expected !== actual) problems.push(`${key}: placeholders {${expected}} vs {${actual}}`);
  }
  for (const key of Object.keys(translation)) {
    if (!(key in source)) problems.push(`extra key: ${key}`);
  }
  return problems;
}
