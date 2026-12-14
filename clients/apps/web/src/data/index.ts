/**
 * What the screens of the signed-in app read their data through (m3-web-chat, m3-web-nav and
 * later features import from here only; never from `@yanki/core`'s internals or another feature).
 *
 * Inside the shell the gate provides the running client and the directory cache, so every hook
 * below works in any component under the shell:
 *
 * - the conversation list: `useConversationIds()` for the order, `useConversation(id)` per row
 *   (a new message re-renders the list and that one row);
 * - one conversation: `useConversation(id)`, or `useConversationStatus(id)` where its absence
 *   matters (a link: "not found" only once the list is synchronised); its name:
 *   `useConversationName(view)` (a channel outside its team's tree with its team's name, P20 (fz);
 *   `{ inTeam: true }` inside the tree), drawn with `ConversationTitleText` from
 *   `useConversationTitle(view)`; its last line: `useLastMessage(id)` (the message view: an own
 *   edit or delete in the queue shows at once); its timeline: `useTimeline(id, { readable, start })`
 *   (`TimelineSnapshot` has the contract a virtualized list relies on), with `usePageReadable()`
 *   for `readable`;
 * - the writing field's drafts: `useDrafts()` (in the user's local store, deleted with it);
 * - typing and presence: `useConversationFocus(id)` while a conversation is open (indicators
 *   arrive only for focused conversations), `useTyping(id)`, `usePresenceInterest(ids)` with
 *   `usePresence(userId)`;
 * - names: `useUserName(userId)` (a sober placeholder until known), `useDirectoryUser(userId)`
 *   for the whole entry; where a name is drawn, `<NamePlaceholder />` while that is `undefined`;
 * - connection: `useConnectionState()` (the shell's indicator), `useRealtimeState()`;
 * - the session: `useSession()`; the feature level: `useFeatureLevel()`, and where an M3 control
 *   is drawn `useM3Gate()` (`open`, `unknown` before any level is known: no control and no
 *   reason; `closed`: a node announced a lower level, the only state that says so);
 * - whether this tab is out of date (a newer version took its local store over): `useOutdated()`
 *   (nothing can be queued any more; offer the reload, never "try again");
 * - actions: `useChatClient()` (send, retry, discard, delete, create a DM or a group, …).
 * - M3 (m3-web-features): a thread for the thread panel, `useThread(conversationId, rootId)` (it
 *   never marks anything read); the Activity view, `useActivity()`; the failed edits, deletes and
 *   reactions, `useOperationFailure(conversationId, messageId, clientMsgId)` near a message (or,
 *   in a list, `useOperationFailures(conversationId)` once and `latestFailure` per row) and
 *   `useOperationFailureListener` to announce them (`useFailureLog()` to dismiss or forget one).
 */
export {
  useChatClient,
  useChatSelector,
  useConversation,
  useConversationFocus,
  useConversationIds,
  useConversationStatus,
  useDirectoryCache,
  useDirectoryUser,
  useDrafts,
  useFeatureLevel,
  useLastMessage,
  useMessageLimits,
  usePresence,
  usePresenceInterest,
  useRealtimeState,
  useSelfId,
  useTimeline,
  useTyping,
  useUnreadConversationCount,
  TIMELINE_BASE_INDEX,
  useActivity,
  latestFailure,
  useFailureLog,
  useOperationFailure,
  useOperationFailureListener,
  useOperationFailures,
  useThread,
} from '@yanki/hooks';
export type {
  ConversationStatus,
  DirectoryLookup,
  DraftStore,
  Timeline,
  TimelineEntry,
  TimelineJump,
  TimelineOptions,
  TimelineSnapshot,
  TimelineStart,
  Activity,
  FailureLog,
  FailureNote,
  Thread,
  ThreadRootState,
} from '@yanki/hooks';
// Three helpers of the lazily loaded parts (teams, search, admin, a message's actions) are imported
// from their own modules, not from here, so they stay out of the first load: the people picker
// over the directory, `./people/UserPicker.tsx` (`UserPicker`, `useUserSearch`), a list endpoint
// read page by page, `./paged.ts` (`usePaged`), and a message's link, `./messageLink.ts`
// (`formatMessageLink`, `parseMessageLink`). A module this file re-exports joins the first load's
// chunk (`vite.config.ts`) as soon as any part uses it, lazy or not.
export { useConnectionState } from '../platform/connection.ts';
export { isHttpAnswer, useRetryOnReconnect } from './reconnect.ts';
export { useSession } from '../platform/session.ts';
export {
  nameWithTeam,
  TEAM_SEPARATOR,
  useConversationName,
  useConversationNamer,
  useConversationTitle,
  useConversationTitler,
  usePageReadable,
  useTeamName,
  useUserName,
} from './hooks.ts';
export type { ConversationTitle, NameOptions } from './hooks.ts';
export { ConversationTitleText } from './ConversationTitle.tsx';
export { NamePlaceholder } from './NamePlaceholder.tsx';
export { useM3Gate } from './featureGate.ts';
export type { M3Gate } from './featureGate.ts';
export { OutdatedContext, useOutdated } from './outdated.ts';
