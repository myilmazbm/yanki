import type { RegisteredRouter } from '@tanstack/react-router';
import type { DetailsState } from '../../shell/channelDetails.ts';

/**
 * The history is on the entry the open conversation's header pushed for `channelId`'s details, so
 * the entry before it is that channel's conversation (also after a reload of the details).
 */
export function onChannelDetailsEntry(router: RegisteredRouter, channelId: string): boolean {
  // Any other entry's state has no such key.
  const state = router.history.location.state as Partial<DetailsState>;
  return state.yankiChannelDetails === channelId && router.history.canGoBack();
}

/** The entry a step back is leaving, until the history moved: a second close does nothing. */
let leaving: string | undefined;

/**
 * Steps back from the header's details entry onto the conversation's, so the dialog's close and
 * the browser's Back end on the same entry. `then` runs once the history is there, to replace that
 * entry (P20 (hd)): the user left the channel, or followed "open the channel", and Back must not
 * reach the details or a conversation they are no longer in.
 */
export function stepBackFromChannelDetails(router: RegisteredRouter, then?: () => void): void {
  const { __TSR_key: key, __TSR_index: index } = router.history.location.state;
  if (key !== undefined && key === leaving) return;
  leaving = key;
  const stop = router.history.subscribe(({ location }) => {
    stop();
    leaving = undefined;
    // One entry back, not moved elsewhere meanwhile: the conversation's entry.
    if (location.state.__TSR_index === index - 1) then?.();
  });
  router.history.back();
}
