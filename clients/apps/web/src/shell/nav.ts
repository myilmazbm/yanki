import type { ShellMessages } from './i18n.tr.ts';

/**
 * One entry of the navigation rail (decision K3: Chat, Teams, Activity, Search, Settings). An
 * entry without `to` is a section that is not built yet; the feature that builds it gives it a
 * path (and later its own label from its own catalog).
 */
export interface NavEntry {
  readonly id: string;
  readonly label: (t: ShellMessages) => string;
  readonly to?: '/' | '/admin';
  /** Shown only to organisation administrators. */
  readonly adminOnly?: boolean;
}

export const navEntries: readonly NavEntry[] = [
  { id: 'chat', label: (t) => t.navChat, to: '/' },
  { id: 'teams', label: (t) => t.navTeams },
  { id: 'activity', label: (t) => t.navActivity },
  { id: 'search', label: (t) => t.navSearch },
  { id: 'settings', label: (t) => t.navSettings },
  { id: 'admin', label: (t) => t.navAdmin, to: '/admin', adminOnly: true },
];
