// Whether calls and meetings are announced to this connection, for lazy parts outside the calls
// chunk (P43: the new-chat page's "start a meeting", the meeting link's notice where meetings do
// not exist), and the new-chat page's way to leave a meeting link. Only lazy parts import it, by its own path (not through `data/index.ts`), so it stays
// out of the first load (web README "İlk yük").
import type { ChatClient } from '@yanki/core';

/**
 * `CALLS_LEVEL` of `features/calls/loader.tsx` (the core's `CALLS_FEATURE_LEVEL`), written out: the
 * first load exports nothing more for it (a test pins the copies).
 */
export const MEETINGS_LEVEL = 5;

/**
 * Whether calls are announced to this connection, as the calls entry's `available` (the
 * conversation header's call button) reads it: the effective feature level is 5 or more and the
 * node's `Welcome` says `callsEnabled`. `undefined` while the connection is not open (its
 * `Welcome` is not known then).
 */
export function callsAnnounced(chat: ChatClient): boolean | undefined {
  const welcome = chat.ws.welcome;
  if (welcome === null) return undefined;
  return (
    chat.store.getState().featureLevel >= MEETINGS_LEVEL && welcome.limits?.callsEnabled === true
  );
}

/**
 * `leaveMeetingLink` of `platform/meetingLink.ts` for the new-chat page, written out with the key
 * (`MEETING_LINK_KEY` there): the first load exports nothing more for it (a test pins the copies).
 */
export function leaveMeetingLink(href: string): void {
  sessionStorage.setItem('yanki.meet', href);
  dispatchEvent(new Event('yanki.meet'));
}
