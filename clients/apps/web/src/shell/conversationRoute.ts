import { createRoute } from '@tanstack/react-router';
import { createElement } from 'react';
import { chatRoute } from '../features/sidebar/routes.ts';
import { parseSeq } from '../features/timeline/index.ts';
import { ConversationScreen } from './ConversationScreen.tsx';

const UUID = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i;

/** The `thread` search parameter: a root's id, anything else is no thread. */
function parseThread(value: unknown): string | undefined {
  // eslint-disable-next-line no-restricted-syntax -- an ASCII UUID, not text a user reads
  return typeof value === 'string' && UUID.test(value) ? value.toLowerCase() : undefined;
}

/**
 * `/chat/$conversationId`: a conversation open in the Chat section, beside the list (the list's
 * route is the parent and marks this row). `?seq=<seq>` shows that message in its surroundings
 * (P19 (f)): this is the one entry point of a jump to a message (search results, Activity items,
 * a link to a message); the timeline loads what the device does not hold. Going back to the
 * newest messages drops `seq` from the address (replacing the history entry), so a reload opens
 * the conversation as usual and Back returns to the page before the jump. `?thread=<rootId>` opens
 * that root's thread in the side pane (K3), so the panel survives a reload; `message` (a message
 * link's id, `data/messageLink.ts`) is accepted and not used here.
 *
 * The shell defines it because it joins features (the timeline, the writing field, the thread
 * panel, the reactions), which may not import each other.
 */
export const conversationRoute = createRoute({
  getParentRoute: () => chatRoute,
  path: '$conversationId',
  validateSearch: (search: Record<string, unknown>): { seq?: string; thread?: string } => {
    const seq = parseSeq(search.seq);
    const thread = parseThread(search.thread);
    return {
      ...(seq === undefined ? {} : { seq: seq.toString() }),
      ...(thread === undefined ? {} : { thread }),
    };
  },
  component: function ConversationRoute() {
    const { conversationId } = conversationRoute.useParams();
    const { seq, thread } = conversationRoute.useSearch();
    const navigate = conversationRoute.useNavigate();
    return createElement(ConversationScreen, {
      conversationId,
      targetSeq: parseSeq(seq),
      threadId: thread,
      onLeaveTarget: () => {
        void navigate({
          search: (previous) => (previous.thread === undefined ? {} : { thread: previous.thread }),
          replace: true,
        });
      },
      onOpenThread: (rootId: string) => {
        void navigate({ search: (previous) => ({ ...previous, thread: rootId }) });
      },
      onCloseThread: () => {
        void navigate({
          search: (previous) => (previous.seq === undefined ? {} : { seq: previous.seq }),
        });
      },
    });
  },
});
