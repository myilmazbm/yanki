import { createRoute } from '@tanstack/react-router';
import { createElement } from 'react';
import { chatRoute } from '../features/sidebar/routes.ts';
import { parseSeq } from '../features/timeline/index.ts';
import { ConversationScreen } from './ConversationScreen.tsx';

/**
 * `/chat/$conversationId`: a conversation open in the Chat section, beside the list (the list's
 * route is the parent and marks this row). `?seq=<seq>` shows that message in its surroundings
 * (P19 (f)): this is the one entry point of a jump to a message (search results, Activity items,
 * a link to a message); the timeline loads what the device does not hold. Going back to the
 * newest messages drops `seq` from the address (replacing the history entry), so a reload opens
 * the conversation as usual and Back returns to the page before the jump.
 *
 * The shell defines it because it joins two features (the timeline and the writing field), which
 * may not import each other.
 */
export const conversationRoute = createRoute({
  getParentRoute: () => chatRoute,
  path: '$conversationId',
  validateSearch: (search: Record<string, unknown>): { seq?: string } => {
    const seq = parseSeq(search.seq);
    return seq === undefined ? {} : { seq: seq.toString() };
  },
  component: function ConversationRoute() {
    const { conversationId } = conversationRoute.useParams();
    const { seq } = conversationRoute.useSearch();
    const navigate = conversationRoute.useNavigate();
    return createElement(ConversationScreen, {
      conversationId,
      targetSeq: parseSeq(seq),
      onLeaveTarget: () => {
        void navigate({ search: {}, replace: true });
      },
    });
  },
});
