import type { Formatters } from '@yanki/i18n';

const UNITS = ['B', 'KB', 'MB', 'GB'] as const;

/** A file's size in the units Windows shows (1 KB = 1024 bytes), one decimal from KB up. */
export function formatSize(bytes: number, format: Formatters): string {
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < UNITS.length - 1) {
    value /= 1024;
    unit += 1;
  }
  const shown = unit === 0 ? value : Math.round(value * 10) / 10;
  return `${format.number(shown, 'decimal')} ${UNITS[unit] ?? 'B'}`;
}

/** A direction mark or override (LRM, RLM, LRE to RLO, LRI to PDI). */
const isBidi = (c: string): boolean => {
  const code = c.codePointAt(0) ?? 0;
  return (
    code === 0x200e ||
    code === 0x200f ||
    (code >= 0x202a && code <= 0x202e) ||
    (code >= 0x2066 && code <= 0x2069)
  );
};

/**
 * A name a person gave with its direction marks made visible (the same rule as `shownName` of
 * `text/plainText.ts`, which the first load holds; a test keeps the two equal).
 */
export function shownName(name: string): string {
  return Array.from(name, (c) => (isBidi(c) ? '_' : c)).join('');
}
