import { createRoute, notFound } from '@tanstack/react-router';
import { signInRoute } from '../features/auth/routes.ts';
import { newChatRoute } from '../features/people/routes.ts';
import { settingsRoute } from '../features/settings/routes.ts';
import {
  chatIndexRoute,
  chatRoute,
  conversationRoute,
  homeRoute,
} from '../features/sidebar/routes.ts';
import { appRoute, rootRoute } from './roots.ts';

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
  appRoute.addChildren([
    homeRoute,
    chatRoute.addChildren([chatIndexRoute, conversationRoute]),
    newChatRoute,
    settingsRoute,
    adminRoute,
  ]),
]);
