/**
 * Renders the tokens as the web stylesheet `css/tokens.css` (pure string, no DOM).
 *
 * The stylesheet is committed and imported by the web app's global CSS; `test/css.test.ts` fails
 * when it differs from this rendering, and rewrites it when `YANKI_UPDATE_TOKENS=1` is set.
 *
 * Output:
 * - `--yk-*` variables: the light theme on `:root` and on `[data-theme='light']`, the dark theme
 *   under `prefers-color-scheme: dark` unless the user chose light, and on `[data-theme='dark']`
 *   (any element, so a page can show both themes side by side);
 * - durations set to 0 under `prefers-reduced-motion: reduce`;
 * - a Tailwind `@theme inline` block that replaces Tailwind's default colours, fonts, type scale,
 *   radii, shadows and easings with these, so a utility can only name a token.
 */
import {
  duration,
  easing,
  fontFamily,
  fontSize,
  fontWeight,
  layout,
  radius,
  shadow,
  size,
  spaceUnit,
  themes,
  zIndex,
} from './tokens.js';
import type { ThemeColors } from './tokens.js';

const kebab = (name: string): string => name.replace(/[A-Z]/g, (c) => `-${c.toLowerCase()}`);
const rem = (px: number): string => `${String(px / 16)}rem`;
const px = (value: number): string => `${String(value)}px`;

function colorVars(colors: ThemeColors, indent: string): string[] {
  return (Object.keys(colors) as (keyof ThemeColors)[]).map(
    (role) => `${indent}--yk-color-${kebab(role)}: ${colors[role]};`,
  );
}

function staticVars(): string[] {
  const lines = [`--yk-space-unit: ${rem(spaceUnit)};`];
  for (const [k, v] of Object.entries(radius)) lines.push(`--yk-radius-${k}: ${px(v)};`);
  for (const [k, v] of Object.entries(fontSize)) {
    lines.push(`--yk-text-${k}: ${rem(v.size)};`);
    lines.push(`--yk-text-${k}-line-height: ${rem(v.lineHeight)};`);
  }
  for (const [k, v] of Object.entries(fontWeight))
    lines.push(`--yk-font-weight-${k}: ${String(v)};`);
  for (const [k, v] of Object.entries(fontFamily)) lines.push(`--yk-font-${k}: ${v};`);
  for (const [k, v] of Object.entries(zIndex)) lines.push(`--yk-z-${k}: ${String(v)};`);
  for (const [k, v] of Object.entries(duration)) lines.push(`--yk-duration-${k}: ${String(v)}ms;`);
  for (const [k, v] of Object.entries(easing)) lines.push(`--yk-ease-${k}: ${v};`);
  for (const [k, v] of Object.entries(size)) {
    // Control and avatar sizes follow the type scale (rem); focus geometry stays in pixels.
    lines.push(`--yk-size-${kebab(k)}: ${k.startsWith('focus') ? px(v) : rem(v)};`);
  }
  for (const [k, v] of Object.entries(layout)) lines.push(`--yk-layout-${kebab(k)}: ${rem(v)};`);
  for (const [k, v] of Object.entries(shadow)) lines.push(`--yk-shadow-${k}: ${v};`);
  return lines.map((line) => `  ${line}`);
}

function themeBlock(): string[] {
  const lines = [
    '--color-*: initial;',
    '--font-*: initial;',
    '--text-*: initial;',
    '--font-weight-*: initial;',
    '--radius-*: initial;',
    '--shadow-*: initial;',
    '--ease-*: initial;',
    '--spacing: var(--yk-space-unit);',
  ];
  for (const role of Object.keys(themes.light)) {
    lines.push(`--color-${kebab(role)}: var(--yk-color-${kebab(role)});`);
  }
  for (const k of Object.keys(fontFamily)) lines.push(`--font-${k}: var(--yk-font-${k});`);
  // Tailwind's preflight reads these for the page and for code elements.
  lines.push('--default-font-family: var(--yk-font-sans);');
  lines.push('--default-mono-font-family: var(--yk-font-mono);');
  for (const k of Object.keys(fontSize)) {
    lines.push(`--text-${k}: var(--yk-text-${k});`);
    lines.push(`--text-${k}--line-height: var(--yk-text-${k}-line-height);`);
  }
  for (const k of Object.keys(fontWeight)) {
    lines.push(`--font-weight-${k}: var(--yk-font-weight-${k});`);
  }
  for (const k of Object.keys(radius)) lines.push(`--radius-${k}: var(--yk-radius-${k});`);
  for (const k of Object.keys(shadow)) lines.push(`--shadow-${k}: var(--yk-shadow-${k});`);
  for (const k of Object.keys(easing)) lines.push(`--ease-${k}: var(--yk-ease-${k});`);
  return lines.map((line) => `  ${line}`);
}

export function renderTokensCss(): string {
  const durations = Object.keys(duration).map((k) => `    --yk-duration-${k}: 0ms;`);
  return [
    '/* Generated from packages/tokens/src by test/css.test.ts. Do not edit:',
    '   change the tokens, then run `YANKI_UPDATE_TOKENS=1 pnpm --filter @yanki/tokens test`. */',
    '',
    ":root,\n[data-theme='light'] {",
    '  color-scheme: light;',
    ...colorVars(themes.light, '  '),
    '}',
    '',
    ':root {',
    ...staticVars(),
    '}',
    '',
    '@media (prefers-color-scheme: dark) {',
    "  :root:not([data-theme='light']) {",
    '    color-scheme: dark;',
    ...colorVars(themes.dark, '    '),
    '  }',
    '}',
    '',
    "[data-theme='dark'] {",
    '  color-scheme: dark;',
    ...colorVars(themes.dark, '  '),
    '}',
    '',
    '@media (prefers-reduced-motion: reduce) {',
    '  :root {',
    ...durations,
    '  }',
    '}',
    '',
    '@theme inline {',
    ...themeBlock(),
    '}',
    '',
  ].join('\n');
}
