// @yanki/hooks: React hooks over @yanki/core for the web, desktop and mobile apps. React only: no
// DOM, no React Native (the mobile app uses it too). The app provides the running client
// (`ChatClientProvider`) and the directory cache (`DirectoryProvider`); screens read through these.
export { ChatClientProvider, useChatClient, useOptionalChatClient } from './context.js';
export {
  DirectoryCache,
  DirectoryProvider,
  useDirectoryCache,
  useDirectoryUser,
} from './directory.js';
export type { DirectoryCacheOptions, DirectoryLookup, DirectoryRecord } from './directory.js';
export { DraftProvider, DRAFTS_KEY, DraftStore, useDrafts } from './drafts.js';
export type { DraftStoreOptions } from './drafts.js';
export { EMPTY, normalizeId, sameItems } from './equality.js';
export { MAX_FOCUS, MAX_PRESENCE, useConversationFocus, usePresenceInterest } from './interest.js';
export { useLastMessage } from './lastMessage.js';
export { useConversationStatus, useListSynced } from './status.js';
export type { ConversationStatus } from './status.js';
export {
  countsAsUnread,
  useChatSelector,
  useConversation,
  useConversationIds,
  useFeatureLevel,
  useMessageLimits,
  usePresence,
  useRealtimeState,
  useSelfId,
  useTyping,
  useUnreadConversationCount,
} from './store.js';
export { TIMELINE_BASE_INDEX, TimelineWindow, useTimeline } from './timeline.js';
export type {
  Timeline,
  TimelineEntry,
  TimelineJump,
  TimelineOptions,
  TimelinePlacement,
  TimelineSnapshot,
  TimelineStart,
} from './timeline.js';
// M3 (m3-web-features): the thread panel's window, the Activity view, the failed operations.
export { ThreadWindow, useThread } from './thread.js';
export type { Thread, ThreadRootState, ThreadSnapshot } from './thread.js';
export { ActivityFeed, useActivity } from './activity.js';
export type { Activity, ActivitySnapshot } from './activity.js';
export {
  failureLogOf,
  FailureLog,
  latestFailure,
  useFailureLog,
  useOperationFailure,
  useOperationFailureListener,
  useOperationFailures,
} from './failures.js';
export type { FailureNote } from './failures.js';
