// A meeting's link waiting in this tab (docs/protocol.md "Toplantılar": the secret is in the
// address's fragment, so that no request line carries it). In the first load, and as small as it
// can be (a module the entry reaches ships whole: what only lazy parts need is not added here).
// The link's route (`features/calls/meeting/route.ts`), a message body's link to this origin's
// `/meet` (`features/timeline/Body.tsx`) and the new-chat page (a copy in
// `features/people/NewChatPage.tsx`) leave a link; the other-tab screen says that one waits. The calls chunk
// takes it (`features/calls/root.tsx` -> `meeting/link/`), or the chunk of `meeting/unavailable/`
// removes it where meetings do not exist; the event of the same name tells them that a link was
// left while they run. A sign-out in this tab removes it too (`session.ts`, P43 (h)): it does not
// wait for whoever signs in next in this tab. A session the server ends (`endSession`: revoked,
// which includes a sign-out in another tab, or expired) does not remove it yet. Every copy of the
// key is pinned by a test.

/** Where a waiting link is kept (this tab's session storage), and the event that says one came. */
export const MEETING_LINK_KEY = 'yanki.meet';

/**
 * Leaves `href` (`/meet`, `/meet/<call id>`, `#<secret>`: a path, never an origin) for the calls
 * chunk and tells it at once.
 */
export function leaveMeetingLink(href: string): void {
  sessionStorage.setItem(MEETING_LINK_KEY, href);
  dispatchEvent(new Event(MEETING_LINK_KEY));
}
