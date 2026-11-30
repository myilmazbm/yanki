import { createRoute, notFound } from '@tanstack/react-router';
import { signInRoute } from '../features/auth/routes.ts';
import { ChatPlaceholder } from '../shell/ChatPlaceholder.tsx';
import { appRoute, rootRoute } from './roots.ts';

/** `/`: the Chat section (placeholder until m3-web-nav and m3-web-chat). */
const homeRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/',
  component: ChatPlaceholder,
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
  appRoute.addChildren([homeRoute, adminRoute]),
]);
