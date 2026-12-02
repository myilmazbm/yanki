import type {
  ChatState,
  ChatStore,
  ConversationView,
  MessageLimits,
  WsClientState,
} from '@yanki/core';
import { useCallback, useMemo, useSyncExternalStore } from 'react';
import { useChatClient } from './context.js';
import { EMPTY, normalizeId, sameItems } from './equality.js';

/**
 * A getter that runs `select` once per store state and keeps the previous result while
 * `isEqual` says nothing changed, so React sees the same value and does not re-render.
 */
function selectorSnapshot<T>(
  store: ChatStore,
  select: (state: ChatState) => T,
  isEqual: (a: T, b: T) => boolean,
): () => T {
  let last: { readonly state: ChatState; readonly value: T } | undefined;
  return () => {
    const state = store.getState();
    if (last?.state === state) return last.value;
    const value = select(state);
    last = { state, value: last !== undefined && isEqual(last.value, value) ? last.value : value };
    return last.value;
  };
}

function useSubscribe(store: ChatStore): (listener: () => void) => () => void {
  return useCallback((listener: () => void) => store.subscribe(listener), [store]);
}

/**
 * A slice of the chat state. The component re-renders only when the slice changes by `isEqual`
 * (default `Object.is`). `select` and `isEqual` must keep their identity between renders (a
 * module-level function, `useCallback`, or the React Compiler's memoization); a new function on
 * every render still works but recomputes the slice each time.
 */
export function useChatSelector<T>(
  select: (state: ChatState) => T,
  isEqual: (a: T, b: T) => boolean = Object.is,
): T {
  const { store } = useChatClient();
  const subscribe = useSubscribe(store);
  const getSnapshot = useMemo(
    () => selectorSnapshot(store, select, isEqual),
    [store, select, isEqual],
  );
  return useSyncExternalStore(subscribe, getSnapshot);
}

const conversationIds = (state: ChatState): readonly string[] =>
  state.conversations.map((conversation) => conversation.id);

/**
 * The ids of the conversation list in the store's order (newest message first). The array keeps
 * its identity until a conversation is added, removed or moves, so a list renders its rows by id
 * and each row reads its own {@link useConversation}: a new message re-renders the list and that
 * one row, not every row.
 */
export function useConversationIds(): readonly string[] {
  return useChatSelector(conversationIds, sameItems);
}

/**
 * One conversation's view, `undefined` while the store does not know it. The object keeps its
 * identity until something of this conversation changes (its row, its unread count, its
 * messages version, its pending sends), so the component re-renders only then.
 */
export function useConversation(conversationId: string | undefined): ConversationView | undefined {
  const { store } = useChatClient();
  const subscribe = useSubscribe(store);
  const id = conversationId === undefined ? undefined : normalizeId(conversationId);
  const getSnapshot = useCallback(
    () => (id === undefined ? undefined : store.conversation(id)),
    [store, id],
  );
  return useSyncExternalStore(subscribe, getSnapshot);
}

/**
 * Whether a conversation counts in the page title's counter (P20 (bj)): never when muted or at
 * notify level `none`; at `all` (the default) when it has unread messages; at `mentions` only when
 * it has a mention of the user or the everyone indicator is on.
 */
export function countsAsUnread(conversation: ConversationView): boolean {
  if (conversation.muted === true) return false;
  switch (conversation.notifyLevel ?? 'all') {
    case 'none':
      return false;
    case 'mentions':
      return conversation.mentionCount > 0 || conversation.everyoneMention;
    case 'all':
      return conversation.unread > 0n;
  }
}

const unreadConversations = (state: ChatState): number =>
  state.conversations.reduce(
    (count, conversation) => (countsAsUnread(conversation) ? count + 1 : count),
    0,
  );

/** How many conversations count as unread by {@link countsAsUnread} (the page title's counter). */
export function useUnreadConversationCount(): number {
  return useChatSelector(unreadConversations);
}

const connection = (state: ChatState): WsClientState => state.connection;

/** The realtime client's state (`open` = connected). */
export function useRealtimeState(): WsClientState {
  return useChatSelector(connection);
}

const featureLevel = (state: ChatState): number => state.featureLevel;

/**
 * The effective feature level (docs/m3-plan.md P19 g): show an M3 view closed or empty while it
 * is below `FEATURE_LEVEL_M3`. The core refuses the M3 calls itself; screens do not gate calls.
 */
export function useFeatureLevel(): number {
  return useChatSelector(featureLevel);
}

const limits = (state: ChatState): Readonly<MessageLimits> => state.limits;

/** The limits of the latest `Welcome` (the composer's counter, for example). */
export function useMessageLimits(): Readonly<MessageLimits> {
  return useChatSelector(limits);
}

const selfId = (state: ChatState): string | null => state.userId;

/** The signed-in user's id as the engine knows it (`null` before the store is opened). */
export function useSelfId(): string | null {
  return useChatSelector(selfId);
}

/** The users typing in a conversation now, oldest indicator first; the same array until it changes. */
export function useTyping(conversationId: string): readonly string[] {
  const id = normalizeId(conversationId);
  const select = useCallback((state: ChatState) => state.typing.get(id) ?? EMPTY, [id]);
  return useChatSelector(select, sameItems);
}

/**
 * Whether a user is online: `undefined` while nobody subscribed to them (see
 * `usePresenceInterest`), before the first answer, and while this client's own connection is not
 * open (the core forgets presence then; the next subscription's snapshot fills it again).
 */
export function usePresence(userId: string): boolean | undefined {
  const id = normalizeId(userId);
  const select = useCallback((state: ChatState) => state.presence.get(id), [id]);
  return useChatSelector(select);
}
