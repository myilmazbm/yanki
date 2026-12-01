import { Bell, MessageSquare, Search, Settings, ShieldCheck, Users } from 'lucide-react';
import type { LucideIcon } from 'lucide-react';

type NavLabel = 'navChat' | 'navTeams' | 'navActivity' | 'navSearch' | 'navSettings' | 'navAdmin';

/**
 * One entry of the navigation rail (decision K3: Chat, Teams, Activity, Search, Settings). An
 * entry without `to` is a section that is not built yet; the feature that builds it gives it a
 * path once its route exists.
 */
export interface NavEntry {
  readonly id: string;
  /** Key of the shell's catalog. */
  readonly label: NavLabel;
  readonly icon: LucideIcon;
  readonly to?: '/chat' | '/teams' | '/activity' | '/search' | '/settings' | '/admin';
  /** Shown only to organisation administrators. */
  readonly adminOnly?: boolean;
}

export const navEntries: readonly NavEntry[] = [
  { id: 'chat', label: 'navChat', icon: MessageSquare, to: '/chat' },
  { id: 'teams', label: 'navTeams', icon: Users, to: '/teams' },
  { id: 'activity', label: 'navActivity', icon: Bell, to: '/activity' },
  { id: 'search', label: 'navSearch', icon: Search, to: '/search' },
  { id: 'settings', label: 'navSettings', icon: Settings, to: '/settings' },
  { id: 'admin', label: 'navAdmin', icon: ShieldCheck, to: '/admin', adminOnly: true },
];
