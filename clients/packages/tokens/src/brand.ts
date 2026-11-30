/**
 * The brand: the one file to edit for the brand colours, the in-app logo and the product name
 * the app shows (decision K3).
 *
 * Not derived from it today: the browser's favicon and the page title in `apps/web/index.html`,
 * and the desktop and installer icons. Whether K3 covers those (generated from `logo` at build
 * time) or is scoped to the above is open for the lead.
 *
 * The accent ramp is the brand colour in each theme, with its hover and pressed states and the
 * colour of text drawn on it. `test/contrast.test.ts` checks every pair the components rely on
 * (WCAG AA), so a new brand colour that is too light or too dark fails the client tests instead
 * of shipping unreadable buttons. After an edit, regenerate the stylesheet:
 * `YANKI_UPDATE_TOKENS=1 pnpm --filter @yanki/tokens test`.
 */

/** Accent colours of one theme. Hex `#RRGGBB` only (the contrast test parses them). */
export interface AccentRamp {
  /** Fill of primary buttons, selection marks, the logo. */
  readonly accent: string;
  readonly accentHover: string;
  readonly accentActive: string;
  /** Accent-coloured text and links on surfaces; also the focus ring. */
  readonly accentFg: string;
  /** Text and icons drawn on an accent fill. */
  readonly fgOnAccent: string;
  /** Background of a selected row (conversation list, menu); text on it stays `fg`. */
  readonly selected: string;
}

/** One shape of the logo. Colours name a theme role, so the logo follows the brand ramp. */
export interface LogoShape {
  readonly d: string;
  readonly fill?: 'accent' | 'fgOnAccent';
  readonly stroke?: 'accent' | 'fgOnAccent';
  readonly strokeWidth?: number;
}

export interface Brand {
  /** Product name as the app shows it (sign-in screen, logo's accessible name). */
  readonly name: string;
  readonly accent: { readonly light: AccentRamp; readonly dark: AccentRamp };
  /** Vector logo (square). Drawn by the platform's own SVG renderer, never fetched. */
  readonly logo: { readonly viewBox: string; readonly shapes: readonly LogoShape[] };
}

export const brand: Brand = {
  name: 'Yankı',
  accent: {
    light: {
      accent: '#3B55CE',
      accentHover: '#3149B8',
      accentActive: '#2A3FA0',
      accentFg: '#3149B8',
      fgOnAccent: '#FFFFFF',
      selected: '#E3E8FB',
    },
    dark: {
      accent: '#8CA2F5',
      accentHover: '#A3B4F7',
      accentActive: '#B8C6F9',
      accentFg: '#A3B4F7',
      fgOnAccent: '#0B1020',
      selected: '#283255',
    },
  },
  logo: {
    viewBox: '0 0 32 32',
    shapes: [
      {
        d: 'M8 0h16a8 8 0 0 1 8 8v16a8 8 0 0 1-8 8H8a8 8 0 0 1-8-8V8a8 8 0 0 1 8-8z',
        fill: 'accent',
      },
      { d: 'M10 19.5a2.5 2.5 0 1 1 0 5a2.5 2.5 0 1 1 0-5z', fill: 'fgOnAccent' },
      { d: 'M10 15a7 7 0 0 1 7 7', stroke: 'fgOnAccent', strokeWidth: 3 },
      { d: 'M10 9a13 13 0 0 1 13 13', stroke: 'fgOnAccent', strokeWidth: 3 },
    ],
  },
};
