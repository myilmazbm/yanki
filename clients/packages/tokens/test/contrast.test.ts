// WCAG 2.x contrast of the colour pairs the components rely on, in both themes. A palette or
// brand change that makes text unreadable or the focus ring invisible fails here.
import { describe, expect, test } from 'vitest';
import { themes } from '../src/index.js';
import type { ThemeColors, ThemeName } from '../src/index.js';

function luminance(hex: string): number {
  const match = /^#([0-9a-f]{6})$/i.exec(hex);
  if (match?.[1] === undefined) throw new Error(`not a #RRGGBB colour: ${hex}`);
  const n = Number.parseInt(match[1], 16);
  const [r, g, b] = [n >> 16, (n >> 8) & 0xff, n & 0xff].map((channel) => {
    const c = channel / 255;
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  }) as [number, number, number];
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number];
  return (hi + 0.05) / (lo + 0.05);
}

type Role = keyof ThemeColors;
/** Backgrounds that text and controls are drawn on. */
const grounds: Role[] = ['canvas', 'surface', 'raised', 'sunken', 'hover', 'selected'];

/** [foreground, backgrounds, minimum ratio]: 4.5 for text (AA), 3 for non-text (1.4.11). */
const rules: [Role, Role[], number][] = [
  ['fg', grounds, 4.5],
  ['fgMuted', grounds, 4.5],
  ['accentFg', grounds, 4.5],
  ['dangerFg', grounds, 4.5],
  ['fgOnAccent', ['accent', 'accentHover', 'accentActive'], 4.5],
  ['fgOnDanger', ['danger', 'dangerHover'], 4.5],
  ['focus', grounds, 3],
  ['lineStrong', grounds, 3],
  ['accent', grounds, 3],
  ['success', grounds, 3],
  ['warning', grounds, 3],
  ['danger', grounds, 3],
];

describe.each(['light', 'dark'] satisfies ThemeName[])('%s theme', (name) => {
  const colors = themes[name];
  test.each(rules)('%s against its backgrounds', (fg, backgrounds, minimum) => {
    const failures = backgrounds
      .map((bg) => ({ bg, ratio: contrast(colors[fg], colors[bg]) }))
      .filter(({ ratio }) => ratio < minimum)
      .map(({ bg, ratio }) => `${fg} on ${bg}: ${ratio.toFixed(2)} < ${String(minimum)}`);
    expect(failures).toEqual([]);
  });
});
