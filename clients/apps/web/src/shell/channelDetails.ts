import { useRouter } from '@tanstack/react-router';
import type { RegisteredRouter } from '@tanstack/react-router';

/**
 * Which of the conversation's two routes a channel's details were opened from (the team page's
 * `back` search parameter): closing the dialog returns there.
 */
export type ChannelDetailsReturn = 'chat' | 'teams';

/**
 * The history entry the open conversation's header pushed for the details, this page's life only:
 * closing on that entry steps back, so the browser's Back and the dialog's close end on the same
 * entry. Gone after a reload: closing then replaces the entry with the conversation.
 */
let pushed: { readonly index: number; readonly channelId: string } | null = null;

function historyIndex(router: RegisteredRouter): number {
  return router.history.location.state.__TSR_index;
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
    pushed = { index: historyIndex(router) + 1, channelId };
    void router.navigate({
      to: '/teams/$teamId',
      params: { teamId },
      search: { channel: channelId, back },
    });
  };
}

/**
 * The entry the header pushed for `channelId`'s details, if the history is on it now; forgotten
 * once asked for (the team page's close reads it, in the Teams part).
 */
export function takeChannelDetailsEntry(router: RegisteredRouter, channelId: string): boolean {
  const entry = pushed;
  pushed = null;
  return (
    entry !== null &&
    entry.channelId === channelId &&
    entry.index === historyIndex(router) &&
    router.history.canGoBack()
  );
}
