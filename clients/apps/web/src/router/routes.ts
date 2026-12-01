import { createRoute, notFound } from '@tanstack/react-router';
import { createElement } from 'react';
import { signInRoute } from '../features/auth/routes.ts';
import { parseSeq } from '../features/timeline/index.ts';
import { ChatPlaceholder } from '../shell/ChatPlaceholder.tsx';
import { ConversationScreen } from '../shell/ConversationScreen.tsx';
import { appRoute, rootRoute } from './roots.ts';

/** `/`: the Chat section (placeholder until m3-web-nav and m3-web-chat). */
const homeRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/',
  component: ChatPlaceholder,
});

/**
 * `/chat/$conversationId`: a conversation open in the Chat section. `?seq=<seq>` shows that message
 * in its surroundings (P19 (f)): the one entry point of a jump (search results, Activity items).
 *
 * Interim, this branch only: m3-web-nav defines this path in `features/sidebar/routes.ts` on
 * `main`; at the merge (m3-web-stitch, P20 (bm)) its route takes this `validateSearch` and these
 * components, and this route and `shell/ConversationScreen.tsx` go.
 */
export const conversationRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'chat/$conversationId',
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

/**
 * `/admin`: organisation administrators only (others get "not found", the server enforces the
 * rest); its code is a lazy chunk, out of the first load.
 */
const adminRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'admin',
  beforeLoad: ({ context }) => {
    // eslint-disable-next-line @typescript-eslint/only-throw-error -- the router's not-found protocol
    if (!context.session.isOrgAdmin) throw notFound();
  },
}).lazy(() => import('./admin.lazy.ts').then((module) => module.Route));

/** The route tree: the router and the shell only collect what features define. */
export const routeTree = rootRoute.addChildren([
  signInRoute,
  appRoute.addChildren([homeRoute, conversationRoute, adminRoute]),
]);
