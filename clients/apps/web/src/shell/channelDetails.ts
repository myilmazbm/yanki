import { useRouter } from '@tanstack/react-router';
import type { HistoryState } from '@tanstack/react-router';

/**
 * Which of the conversation's two routes a channel's details were opened from (the team page's
 * `back` search parameter): closing the dialog returns there.
 */
export type ChannelDetailsReturn = 'chat' | 'teams';

/**
 * The history state of the entry the open conversation's header pushed for a channel's details:
 * the entry before it is that channel's conversation. Kept by the browser with the entry, so it
 * holds after a reload; an entry opened directly on the details address has none. The team page
 * reads it (`features/teams/detailsHistory.ts`).
 */
export interface DetailsState {
  readonly yankiChannelDetails: string;
}

/**
 * Opens a channel's details from its open conversation (K14, P20 (hc) 3): the dialog the team
 * page owns, on `/teams/<team>?channel=<id>&back=<route>` (it stays in the Teams part).
 */
export function useOpenChannelDetails(): (teamId: string, channelId: string) => void {
  // Read at the click only: a header drawn outside a router (a component test) stays quiet.
  const router = useRouter({ warn: false });
  return (teamId, channelId) => {
    const back: ChannelDetailsReturn = router.state.location.pathname.startsWith('/teams/')
      ? 'teams'
      : 'chat';
    // The router's state type knows its own keys only.
    const state = { yankiChannelDetails: channelId } satisfies DetailsState as HistoryState;
    void router.navigate({
      to: '/teams/$teamId',
      params: { teamId },
      search: { channel: channelId, back },
      state,
    });
  };
}
