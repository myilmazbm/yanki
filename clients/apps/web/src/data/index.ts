/**
 * What the screens of the signed-in app read their data through (m3-web-chat, m3-web-nav and
 * later features import from here only; never from `@yanki/core`'s internals or another feature).
 *
 * Inside the shell the gate provides the running client and the directory cache, so every hook
 * below works in any component under the shell:
 *
 * - the conversation list: `useConversationIds()` for the order, `useConversation(id)` per row
 *   (a new message re-renders the list and that one row);
 * - one conversation: `useConversation(id)`; its timeline: `useTimeline(id, { readable })`
 *   (`TimelineSnapshot` has the contract a virtualized list relies on), with `usePageReadable()`
 *   for `readable`;
 * - typing and presence: `useConversationFocus(id)` while a conversation is open (indicators
 *   arrive only for focused conversations), `useTyping(id)`, `usePresenceInterest(ids)` with
 *   `usePresence(userId)`;
 * - names: `useUserName(userId)` (a sober placeholder until known), `useDirectoryUser(userId)`
 *   for the whole entry;
 * - connection: `useConnectionState()` (the shell's indicator), `useRealtimeState()`;
 * - the session: `useSession()`; the feature level: `useFeatureLevel()`;
 * - actions: `useChatClient()` (send, retry, discard, delete, create a DM or a group, …).
 */
export {
  useChatClient,
  useConversation,
  useConversationFocus,
  useConversationIds,
  useDirectoryCache,
  useDirectoryUser,
  useFeatureLevel,
  useMessageLimits,
  usePresence,
  usePresenceInterest,
  useRealtimeState,
  useSelfId,
  useTimeline,
  useTyping,
  useUnreadConversationCount,
  TIMELINE_BASE_INDEX,
} from '@yanki/hooks';
export type {
  DirectoryLookup,
  Timeline,
  TimelineEntry,
  TimelineOptions,
  TimelineSnapshot,
} from '@yanki/hooks';
export { useConnectionState } from '../platform/connection.ts';
export { useSession } from '../platform/session.ts';
export { usePageReadable, useUserName } from './hooks.ts';
