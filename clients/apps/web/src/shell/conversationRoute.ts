import { createRoute, useNavigate, useParams, useSearch } from '@tanstack/react-router';
import { createElement } from 'react';
import { chatRoute } from '../features/sidebar/routes.ts';
import { teamsRoute } from '../features/teams/routes.ts';
import { parseSeq } from '../features/timeline/index.ts';
import { ConversationScreen } from './ConversationScreen.tsx';

const UUID = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i;

/** The `thread` search parameter: a root's id, anything else is no thread. */
function parseThread(value: unknown): string | undefined {
  // eslint-disable-next-line no-restricted-syntax -- an ASCII UUID, not text a user reads
  return typeof value === 'string' && UUID.test(value) ? value.toLowerCase() : undefined;
}

/** The search parameters of an open conversation, the same on both of its routes. */
export interface ConversationSearch {
  seq?: string;
  thread?: string;
}

function validateConversationSearch(search: Record<string, unknown>): ConversationSearch {
  const seq = parseSeq(search.seq);
  const thread = parseThread(search.thread);
  return {
    ...(seq === undefined ? {} : { seq: seq.toString() }),
    ...(thread === undefined ? {} : { thread }),
  };
}

/**
 * The route component of an open conversation, for either route: the one conversation screen
 * with the address's `seq` and `thread`, and the navigation that keeps them in the address (on the
 * route it is drawn by: changing `seq` or `thread` never moves the user to another section).
 */
function ConversationRouteScreen() {
  const { conversationId = '' } = useParams({ strict: false });
  const { seq, thread }: ConversationSearch = useSearch({ strict: false });
  const navigate = useNavigate();
  const go = (search: (previous: ConversationSearch) => ConversationSearch, replace = false) => {
    void navigate({
      to: '.',
      search: (previous: ConversationSearch) => search(previous),
      replace,
    });
  };
  return createElement(ConversationScreen, {
    conversationId,
    targetSeq: parseSeq(seq),
    threadId: thread,
    onLeaveTarget: () => {
      go((previous) => (previous.thread === undefined ? {} : { thread: previous.thread }), true);
    },
    onOpenThread: (rootId: string) => {
      go((previous) => ({ ...previous, thread: rootId }));
    },
    onCloseThread: () => {
      go((previous) => (previous.seq === undefined ? {} : { seq: previous.seq }));
    },
  });
}

/**
 * `/chat/$conversationId`: a conversation open in the Chat section, beside the list (the list's
 * route is the parent and marks this row). `?seq=<seq>` shows that message in its surroundings
 * (P19 (f)): this is the one entry point of a jump to a message (search results, Activity items,
 * a link to a message, a notification); the timeline loads what the device does not hold. A jump
 * lands here for every kind of conversation, channels included: the Chat list holds every
 * conversation, and only a channel opened from the Teams section stays there
 * ({@link teamChannelRoute}). Going back to the newest messages drops `seq` from the address
 * (replacing the history entry), so a reload opens the conversation as usual and Back returns to
 * the page before the jump. `?thread=<rootId>` opens that root's thread in the side pane (K3), so
 * the panel survives a reload; `message` (a message link's id, `data/messageLink.ts`) is accepted
 * and not used here.
 *
 * The shell defines it because it joins features (the timeline, the writing field, the thread
 * panel, the reactions), which may not import each other.
 */
export const conversationRoute = createRoute({
  getParentRoute: () => chatRoute,
  path: '$conversationId',
  validateSearch: validateConversationSearch,
  component: ConversationRouteScreen,
});

/**
 * `/teams/channel/$conversationId`: a channel opened from the Teams section (K3: three panes), in
 * its main pane beside the team tree, which stays visible and marks the channel; the rail keeps
 * Teams marked. The same screen as {@link conversationRoute}, with the same `seq` and `thread`
 * parameters and reload behaviour: one screen, two routes. The Teams section's code is a lazy
 * chunk; this route's screen is the shell's (already in the first load), not a copy.
 */
export const teamChannelRoute = createRoute({
  getParentRoute: () => teamsRoute,
  path: 'channel/$conversationId',
  validateSearch: validateConversationSearch,
  component: ConversationRouteScreen,
});
