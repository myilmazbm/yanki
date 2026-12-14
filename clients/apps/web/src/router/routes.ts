import { createRoute, notFound } from '@tanstack/react-router';
import { activityRoute } from '../features/activity/routes.ts';
import { signInRoute } from '../features/auth/routes.ts';
import { meetingLinkRoute } from '../features/calls/meeting/route.ts';
import { newChatRoute } from '../features/people/routes.ts';
import { settingsRoute } from '../features/settings/routes.ts';
import { searchRoute } from '../features/search/routes.ts';
import { chatIndexRoute, chatRoute, homeRoute } from '../features/sidebar/routes.ts';
import { teamRoute, teamsIndexRoute, teamsRoute } from '../features/teams/routes.ts';
import { conversationRoute, teamChannelRoute } from '../shell/conversationRoute.ts';
import { SectionError } from '../shell/PartBoundary.tsx';
import { appRoute, rootRoute } from './roots.ts';

/**
 * `/admin`: organisation administrators only (others get "not found", the server enforces the
 * rest); its code is a lazy chunk, out of the first load. When it cannot be loaded the section's
 * area says so and it loads when the connection is back (`SectionError`).
 */
const adminRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'admin',
  errorComponent: SectionError,
  beforeLoad: ({ context }) => {
    // eslint-disable-next-line @typescript-eslint/only-throw-error -- the router's not-found protocol
    if (!context.session.isOrgAdmin) throw notFound();
  },
}).lazy(() => import('../admin/admin.lazy.ts').then((module) => module.Route));

/** The route tree: the router and the shell only collect what features define. */
export const routeTree = rootRoute.addChildren([
  signInRoute,
  meetingLinkRoute,
  appRoute.addChildren([
    homeRoute,
    chatRoute.addChildren([chatIndexRoute, conversationRoute]),
    newChatRoute,
    teamsRoute.addChildren([teamsIndexRoute, teamRoute, teamChannelRoute]),
    activityRoute,
    searchRoute,
    settingsRoute,
    adminRoute,
  ]),
]);
