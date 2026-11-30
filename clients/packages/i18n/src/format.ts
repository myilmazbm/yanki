/**
 * Locale-aware formatting through the platform's `Intl` objects, created once per locale and
 * option set (constructing them is the expensive part) and only when first used.
 *
 * Platform requirement: `Intl.NumberFormat`, `DateTimeFormat` (with `formatToParts`) and
 * `Collator` for everything; `Intl.PluralRules` for plural messages and `plural`,
 * `Intl.RelativeTimeFormat` for `relativeTime`, `Intl.ListFormat` for `list`. Browsers have them
 * all. Hermes (React Native) does not document the last three: a plain `t()` works without them,
 * plurals, relative times and lists do not. How mobile gets them is open (lead decision).
 */
import type { Locale } from './locale.js';

export type DateStyle = 'short' | 'dayMonth' | 'long' | 'weekday' | 'full';
export type NumberStyle = 'decimal' | 'integer' | 'compact' | 'percent';

export interface Formatters {
  readonly locale: Locale;
  number(value: number, style?: NumberStyle): string;
  /**
   * `short` 30.11.2026 · `dayMonth` 30 Kasım · `long` 30 Kasım 2026 · `weekday` Pazartesi ·
   * `full` 30 Kasım 2026 Pazartesi (Turkish examples).
   */
  date(value: Date | number, style?: DateStyle): string;
  /** Hours and minutes in the locale's clock (24-hour in Turkish). */
  time(value: Date | number): string;
  /** Date and time, for tooltips on message timestamps. */
  dateTime(value: Date | number): string;
  /** "3 dakika önce", "dün", "şimdi": `value` relative to `now`. */
  relativeTime(value: Date | number, now: Date | number): string;
  /** "Ali, Ayşe ve Can" (`and`) or "Ali, Ayşe veya Can" (`or`). */
  list(items: readonly string[], type?: 'and' | 'or'): string;
  /** CLDR plural category of a count. */
  plural(count: number): Intl.LDMLPluralRule;
}

export interface FormatterOptions {
  /** IANA time zone; the platform's own when omitted. */
  readonly timeZone?: string;
}

const dateOptions: Readonly<Record<DateStyle, Intl.DateTimeFormatOptions>> = {
  short: { dateStyle: 'short' },
  dayMonth: { day: 'numeric', month: 'long' },
  long: { dateStyle: 'long' },
  weekday: { weekday: 'long' },
  full: { dateStyle: 'full' },
};

const numberOptions: Readonly<Record<NumberStyle, Intl.NumberFormatOptions>> = {
  decimal: {},
  integer: { maximumFractionDigits: 0 },
  compact: { notation: 'compact', maximumFractionDigits: 1 },
  percent: { style: 'percent', maximumFractionDigits: 0 },
};

const second = 1000;
const minute = 60 * second;
const hour = 60 * minute;
const day = 24 * hour;

/**
 * Unit and amount for a relative time, in the thresholds people expect. Days are calendar days
 * in the formatter's time zone ("dün" is the previous date, not 24 hours ago): `calendarDays`
 * gives their difference.
 */
function relativeUnit(
  deltaMs: number,
  calendarDays: () => number,
): [number, Intl.RelativeTimeFormatUnit] {
  const abs = Math.abs(deltaMs);
  if (abs < 45 * second) return [0, 'second'];
  if (abs < 45 * minute) return [Math.round(deltaMs / minute), 'minute'];
  if (abs < 22 * hour) return [Math.round(deltaMs / hour), 'hour'];
  if (abs < 26 * day) {
    const days = calendarDays();
    // 22 to 24 hours apart on the same date: still hours ("bugün" would hide the time).
    return days === 0 ? [Math.round(deltaMs / hour), 'hour'] : [days, 'day'];
  }
  if (abs < 320 * day) return [Math.round(deltaMs / (30 * day)), 'month'];
  return [Math.round(deltaMs / (365 * day)), 'year'];
}

function once<V>(create: () => V): () => V {
  let value: V | undefined;
  return () => (value ??= create());
}

function lazyMap<K, V>(create: (key: K) => V): (key: K) => V {
  const cache = new Map<K, V>();
  return (key) => {
    let value = cache.get(key);
    if (value === undefined) {
      value = create(key);
      cache.set(key, value);
    }
    return value;
  };
}

function build(locale: Locale, options: FormatterOptions): Formatters {
  const zone: Intl.DateTimeFormatOptions =
    options.timeZone === undefined ? {} : { timeZone: options.timeZone };
  const numbers = lazyMap(
    (style: NumberStyle) => new Intl.NumberFormat(locale, numberOptions[style]),
  );
  const dates = lazyMap(
    (style: DateStyle) => new Intl.DateTimeFormat(locale, { ...dateOptions[style], ...zone }),
  );
  const time = once(() => new Intl.DateTimeFormat(locale, { timeStyle: 'short', ...zone }));
  const dateTime = once(
    () => new Intl.DateTimeFormat(locale, { dateStyle: 'long', timeStyle: 'short', ...zone }),
  );
  // Calendar date of an instant in the zone, as a day number (latn digits whatever the locale).
  const dayParts = once(
    () =>
      new Intl.DateTimeFormat('en-US', {
        year: 'numeric',
        month: 'numeric',
        day: 'numeric',
        ...zone,
      }),
  );
  const dayNumber = (value: number): number => {
    const parts = dayParts().formatToParts(value);
    const part = (type: Intl.DateTimeFormatPartTypes): number =>
      Number(parts.find((p) => p.type === type)?.value);
    return Date.UTC(part('year'), part('month') - 1, part('day')) / day;
  };
  const relative = once(() => new Intl.RelativeTimeFormat(locale, { numeric: 'auto' }));
  const lists = lazyMap(
    (type: 'and' | 'or') =>
      new Intl.ListFormat(locale, { type: type === 'and' ? 'conjunction' : 'disjunction' }),
  );
  const plurals = once(() => new Intl.PluralRules(locale));
  return {
    locale,
    number: (value, style = 'decimal') => numbers(style).format(value),
    date: (value, style = 'long') => dates(style).format(value),
    time: (value) => time().format(value),
    dateTime: (value) => dateTime().format(value),
    relativeTime: (value, now) => {
      const [amount, unit] = relativeUnit(
        Number(value) - Number(now),
        () => dayNumber(Number(value)) - dayNumber(Number(now)),
      );
      return relative().format(amount, unit);
    },
    list: (items, type = 'and') => lists(type).format(items),
    plural: (count) => plurals().select(count),
  };
}

const shared = new Map<string, Formatters>();

/** The formatters of a locale; the same object for the same arguments. */
export function createFormatters(locale: Locale, options: FormatterOptions = {}): Formatters {
  const key = `${locale}|${options.timeZone ?? ''}`;
  let formatters = shared.get(key);
  if (formatters === undefined) {
    formatters = build(locale, options);
    shared.set(key, formatters);
  }
  return formatters;
}
