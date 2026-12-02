import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import type { ChannelDetailsReturn } from '../../shell/channelDetails.ts';
import { SectionError } from '../../shell/PartBoundary.tsx';

/** The Teams section's code (also fetched on idle: its tree works from the local store). */
function load() {
  return import('./teams.lazy.ts');
}

/** Fetches the section's code ahead of its first opening (`shell/conversationParts.ts`). */
export function preloadTeamsSection(): Promise<boolean> {
  return load().then(
    () => true,
    () => false,
  );
}

/**
 * `/teams`: the Teams section (K4): the caller's teams with their channels in the list pane, a
 * team's page in the main pane. Its screens are a lazy chunk, out of the first load. A channel
 * opened from here shows in this section's main pane beside the tree (K3), on
 * `/teams/channel/<id>`, the shell's second route of the one conversation screen
 * (`shell/conversationRoute.ts`); a jump to a message stays on `/chat/<id>?seq=`.
 * A section whose code cannot be loaded shows a note in its area and loads when the connection is
 * back (`SectionError`); the rail and the shell stay.
 */
export const teamsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'teams',
  errorComponent: SectionError,
}).lazy(() => load().then((module) => module.Route));

/** `/teams` with no team open. */
export const teamsIndexRoute = createRoute({
  getParentRoute: () => teamsRoute,
  path: '/',
  errorComponent: SectionError,
}).lazy(() => load().then((module) => module.IndexRoute));

/** What a team's page shows: its channels (the browser), its members. */
export type TeamTab = 'channels' | 'members';

/** The search parameters of a team's page. */
export function validateTeamSearch(search: Record<string, unknown>): {
  tab?: TeamTab;
  channel?: string;
  back?: ChannelDetailsReturn;
} {
  const tab = search.tab === 'members' ? ({ tab: 'members' } as const) : {};
  const channel =
    typeof search.channel === 'string' && /^[\da-f-]{36}$/i.test(search.channel)
      ? { channel: search.channel }
      : {};
  const back: { back?: ChannelDetailsReturn } =
    'channel' in channel && (search.back === 'chat' || search.back === 'teams')
      ? { back: search.back }
      : {};
  return { ...tab, ...channel, ...back };
}

/**
 * `/teams/$teamId?tab=&channel=&back=`: one team. `channel` opens that channel's settings (from
 * the tree's channel menu, or the open channel's header with `back` naming the conversation's
 * route to return to on close); `tab` picks the channel browser (default) or the member list.
 */
export const teamRoute = createRoute({
  getParentRoute: () => teamsRoute,
  path: '$teamId',
  validateSearch: validateTeamSearch,
  errorComponent: SectionError,
}).lazy(() => load().then((module) => module.TeamRoute));
