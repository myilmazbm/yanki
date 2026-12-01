import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';

/**
 * `/teams`: the Teams section (K4): the caller's teams with their channels in the list pane, a
 * team's page in the main pane. Its screens are a lazy chunk, out of the first load. A channel
 * opened from here shows in this section's main pane beside the tree (K3), on
 * `/teams/channel/<id>`, the shell's second route of the one conversation screen
 * (`shell/conversationRoute.ts`); a jump to a message stays on `/chat/<id>?seq=`.
 */
export const teamsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'teams',
}).lazy(() => import('./teams.lazy.ts').then((module) => module.Route));

/** `/teams` with no team open. */
export const teamsIndexRoute = createRoute({
  getParentRoute: () => teamsRoute,
  path: '/',
}).lazy(() => import('./teams.lazy.ts').then((module) => module.IndexRoute));

/** What a team's page shows: its channels (the browser), its members. */
export type TeamTab = 'channels' | 'members';

/** The search parameters of a team's page. */
export function validateTeamSearch(search: Record<string, unknown>): {
  tab?: TeamTab;
  channel?: string;
} {
  const tab = search.tab === 'members' ? ({ tab: 'members' } as const) : {};
  const channel =
    typeof search.channel === 'string' && /^[\da-f-]{36}$/i.test(search.channel)
      ? { channel: search.channel }
      : {};
  return { ...tab, ...channel };
}

/**
 * `/teams/$teamId?tab=&channel=`: one team. `channel` opens that channel's settings (from the
 * tree's channel menu); `tab` picks the channel browser (default) or the member list.
 */
export const teamRoute = createRoute({
  getParentRoute: () => teamsRoute,
  path: '$teamId',
  validateSearch: validateTeamSearch,
}).lazy(() => import('./teams.lazy.ts').then((module) => module.TeamRoute));
