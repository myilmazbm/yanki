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
  const router = useRouter();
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
 * Closes the details opened from a conversation: back to that conversation, or, when the user is
 * no longer in the channel (left it here or elsewhere), onto the team page itself.
 */
export function useCloseChannelDetails(): (target: {
  readonly teamId: string;
  readonly channelId: string;
  readonly back: ChannelDetailsReturn;
  readonly member: boolean;
}) => void {
  const router = useRouter();
  return (target) => {
    const entry = pushed;
    pushed = null;
    if (!target.member) {
      void router.navigate({
        to: '/teams/$teamId',
        params: { teamId: target.teamId },
        replace: true,
      });
      return;
    }
    if (
      entry !== null &&
      entry.channelId === target.channelId &&
      entry.index === historyIndex(router) &&
      router.history.canGoBack()
    ) {
      router.history.back();
      return;
    }
    void router.navigate({
      to: target.back === 'teams' ? '/teams/channel/$conversationId' : '/chat/$conversationId',
      params: { conversationId: target.channelId },
      replace: true,
    });
  };
}
