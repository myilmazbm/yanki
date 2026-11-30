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
export { EMPTY, normalizeId, sameItems } from './equality.js';
export { MAX_FOCUS, MAX_PRESENCE, useConversationFocus, usePresenceInterest } from './interest.js';
export {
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
export type { Timeline, TimelineEntry, TimelineOptions, TimelineSnapshot } from './timeline.js';
