/**
 * `@yanki/tokens`: design tokens of the Yanki clients as typed data (no DOM, no React).
 *
 * Entry points:
 * - `@yanki/tokens`: the values (this file); the web, desktop and mobile apps all read them;
 * - `@yanki/tokens/tokens.css`: the same values as CSS variables plus the Tailwind theme (web);
 * - `@yanki/tokens/web`: the theme preference of a browser page (light, dark or the system's).
 *
 * The brand colour and the logo live in `src/brand.ts` (decision K3).
 */
export { brand } from './brand.js';
export type { AccentRamp, Brand, LogoShape } from './brand.js';
export {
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
export type { ThemeColors, ThemeName } from './tokens.js';

/** The theme a user can choose; `system` follows the operating system. */
export type ThemePreference = 'system' | 'light' | 'dark';

export const themePreferences: readonly ThemePreference[] = ['system', 'light', 'dark'];
