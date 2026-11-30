/**
 * Design tokens: the one definition of colours, spacing, radii, type, z-order and motion.
 *
 * Plain data, no DOM: the web reads them as CSS variables (`css/tokens.css`, generated from this
 * file) through Tailwind's theme; React Native reads the same objects directly. Sizes are in
 * density-independent pixels; the stylesheet turns type and spacing into `rem` so the user's
 * browser font size scales the interface.
 */
import { brand } from './brand.js';

/** Colour roles of one theme. Components name roles, never colour values. */
export interface ThemeColors {
  /** Page background behind the panes. */
  readonly canvas: string;
  /** Panes, cards, list backgrounds. */
  readonly surface: string;
  /** Floating layers: dialogs, menus, tooltips. */
  readonly raised: string;
  /** Recessed areas: the navigation rail. */
  readonly sunken: string;
  /** Hovered row or ghost button. */
  readonly hover: string;
  /** Selected row (from the brand ramp). */
  readonly selected: string;
  /** Decorative separators (no contrast requirement). */
  readonly line: string;
  /** Boundaries of form controls (3:1 against the surfaces controls sit on). */
  readonly lineStrong: string;
  readonly fg: string;
  /** Secondary text: timestamps, hints, placeholders. */
  readonly fgMuted: string;
  readonly fgOnAccent: string;
  readonly accent: string;
  readonly accentHover: string;
  readonly accentActive: string;
  readonly accentFg: string;
  /** Focus indicator (3:1 against every surface). */
  readonly focus: string;
  readonly danger: string;
  readonly dangerHover: string;
  /** Error text on surfaces. */
  readonly dangerFg: string;
  readonly fgOnDanger: string;
  /** Presence "available" and success marks. */
  readonly success: string;
  /** Presence "away" and warning marks. */
  readonly warning: string;
  /** Scrim behind modal dialogs (may be translucent). */
  readonly overlay: string;
}

export type ThemeName = 'light' | 'dark';

const light: ThemeColors = {
  canvas: '#F4F5F7',
  surface: '#FFFFFF',
  raised: '#FFFFFF',
  sunken: '#E9EBEF',
  hover: '#EBEDF1',
  selected: brand.accent.light.selected,
  line: '#DCDFE4',
  lineStrong: '#7A808B',
  fg: '#1A1C21',
  fgMuted: '#555B66',
  fgOnAccent: brand.accent.light.fgOnAccent,
  accent: brand.accent.light.accent,
  accentHover: brand.accent.light.accentHover,
  accentActive: brand.accent.light.accentActive,
  accentFg: brand.accent.light.accentFg,
  focus: brand.accent.light.accentFg,
  danger: '#C0262D',
  dangerHover: '#A81F26',
  dangerFg: '#B0222A',
  fgOnDanger: '#FFFFFF',
  success: '#1E7B3B',
  warning: '#A86A00',
  overlay: 'rgba(15, 17, 21, 0.45)',
};

const dark: ThemeColors = {
  canvas: '#121317',
  surface: '#1A1C21',
  raised: '#24272D',
  sunken: '#0D0E11',
  hover: '#2A2D34',
  selected: brand.accent.dark.selected,
  line: '#30333A',
  lineStrong: '#777D89',
  fg: '#E8E9ED',
  fgMuted: '#A2A7B1',
  fgOnAccent: brand.accent.dark.fgOnAccent,
  accent: brand.accent.dark.accent,
  accentHover: brand.accent.dark.accentHover,
  accentActive: brand.accent.dark.accentActive,
  accentFg: brand.accent.dark.accentFg,
  focus: brand.accent.dark.accentFg,
  danger: '#F2777F',
  dangerHover: '#F58F95',
  dangerFg: '#F58F95',
  fgOnDanger: '#1A0507',
  success: '#52C47E',
  warning: '#E3B341',
  overlay: 'rgba(0, 0, 0, 0.6)',
};

export const themes: Readonly<Record<ThemeName, ThemeColors>> = { light, dark };

/** Spacing grid: every gap and padding is a multiple of this unit (Tailwind's `p-2` = 2 units). */
export const spaceUnit = 4;

export const radius = { sm: 4, md: 6, lg: 8, xl: 12, full: 9999 } as const;

/** Type scale: size and line height. `md` is body text. */
export const fontSize = {
  xs: { size: 12, lineHeight: 16 },
  sm: { size: 13, lineHeight: 18 },
  md: { size: 14, lineHeight: 20 },
  lg: { size: 16, lineHeight: 22 },
  xl: { size: 20, lineHeight: 28 },
  '2xl': { size: 24, lineHeight: 32 },
} as const;

export const fontWeight = { regular: 400, medium: 500, semibold: 600, bold: 700 } as const;

/**
 * Font stacks for the web: the operating system's fonts only (nothing is fetched). Native apps
 * use the platform's system font and ignore these.
 */
export const fontFamily = {
  sans: '"Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, "Helvetica Neue", "Noto Sans", Arial, sans-serif, "Segoe UI Emoji", "Apple Color Emoji", "Noto Color Emoji"',
  mono: '"Cascadia Mono", Consolas, ui-monospace, "SF Mono", Menlo, "Liberation Mono", monospace',
} as const;

/** Stacking order of layers. Popovers sit above dialogs because menus open from dialogs. */
export const zIndex = { sticky: 10, dialog: 40, popover: 50, toast: 60, tooltip: 70 } as const;

/** Motion. With reduced motion requested every duration becomes 0 (web: in the stylesheet). */
export const duration = { fast: 100, normal: 160, slow: 240 } as const;

export const easing = {
  standard: 'cubic-bezier(0.2, 0, 0, 1)',
  exit: 'cubic-bezier(0.3, 0, 1, 1)',
} as const;

/** Component sizes. */
export const size = {
  /** Height of buttons and inputs. */
  controlSm: 28,
  controlMd: 32,
  controlLg: 40,
  iconSm: 16,
  iconMd: 20,
  avatarSm: 24,
  avatarMd: 32,
  avatarLg: 40,
  focusWidth: 2,
  focusOffset: 2,
} as const;

/** Pane widths of the three-pane layout (K3). */
export const layout = {
  rail: 68,
  list: 320,
  panel: 400,
  dialogSm: 400,
  dialogMd: 560,
} as const;

/** Elevation of floating layers (web only; native uses the platform's elevation). */
export const shadow = {
  popover: '0 4px 16px rgba(0, 0, 0, 0.16)',
  dialog: '0 12px 40px rgba(0, 0, 0, 0.28)',
} as const;
