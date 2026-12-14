/**
 * A link in a message body that names one of the app's own addresses (P20 (gi)): a message link
 * (`data/messageLink.ts`), a conversation, a channel or a team on this origin. Such a link is
 * followed by the router in the same tab (a new tab of the app lands on the single-active-tab
 * screen, T13); every other link opens apart, as the format draws it. A meeting's link on this
 * origin (P43 b) stays in the same tab too, in the browser and in the desktop shell, but is not
 * routed: the calls chunk opens it where the person is.
 *
 * The rule is strict on purpose, so nothing that only looks like the app is followed in place:
 * the scheme, host and port must be the page's own (`URL.origin`), the address may carry no user
 * name or password, and the path must be exactly one of the app's addresses with a canonical id
 * (a percent-encoded or otherwise rewritten path does not match). Only the search parameters the
 * conversation route reads are kept (`seq`, `thread`); the rest of the address is dropped.
 */
export type AppAddress =
  | {
      readonly to: '/chat/$conversationId' | '/teams/channel/$conversationId';
      readonly conversationId: string;
      readonly search: { readonly seq?: string; readonly thread?: string };
    }
  | { readonly to: '/teams/$teamId'; readonly teamId: string }
  /**
   * A meeting's link (`/meet`, `/meet/<call id>`, P43 b): `href` is its path and fragment (the
   * secret), left in the tab for the calls chunk (`platform/meetingLink.ts`); the
   * address shown does not change and no request is made.
   */
  | { readonly to: '/meet'; readonly href: string };

const ID = '[\\da-f]{8}-[\\da-f]{4}-[\\da-f]{4}-[\\da-f]{4}-[\\da-f]{12}';
const CHAT = new RegExp(`^/chat/(${ID})/?$`, 'i');
const CHANNEL = new RegExp(`^/teams/channel/(${ID})/?$`, 'i');
const TEAM = new RegExp(`^/teams/(${ID})/?$`, 'i');
const MEET = new RegExp(`^/meet(?:/${ID})?/?$`, 'i');
const UUID = new RegExp(`^${ID}$`, 'i');
const SEQ = /^(?!0)\d{1,19}$/;

/** The app address `href` names on `origin` (the page's `location.origin`), or `undefined`. */
export function appAddress(href: string, origin: string): AppAddress | undefined {
  let url: URL;
  try {
    url = new URL(href);
  } catch {
    return undefined;
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return undefined;
  if (url.origin !== origin || url.username !== '' || url.password !== '') return undefined;
  const path = url.pathname;
  if (MEET.test(path)) return { to: '/meet', href: path + url.hash };
  const team = TEAM.exec(path)?.at(1);
  if (team !== undefined) return { to: '/teams/$teamId', teamId: canonical(team) };
  const chat = CHAT.exec(path)?.at(1);
  const channel = chat === undefined ? CHANNEL.exec(path)?.at(1) : undefined;
  const conversationId = chat ?? channel;
  if (conversationId === undefined) return undefined;
  const seq = url.searchParams.get('seq') ?? '';
  const thread = url.searchParams.get('thread') ?? '';
  return {
    to: chat === undefined ? '/teams/channel/$conversationId' : '/chat/$conversationId',
    conversationId: canonical(conversationId),
    search: {
      ...(SEQ.test(seq) ? { seq } : {}),
      ...(UUID.test(thread) ? { thread: canonical(thread) } : {}),
    },
  };
}

/** A UUID as the app keeps it: lower case (ASCII, not text a user reads). */
function canonical(id: string): string {
  // eslint-disable-next-line no-restricted-syntax -- an ASCII UUID
  return id.toLowerCase();
}
