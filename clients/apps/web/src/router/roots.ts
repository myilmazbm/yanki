import { createRootRouteWithContext, createRoute, Outlet, redirect } from '@tanstack/react-router';
import { createElement } from 'react';
import { ensureSession } from '../features/auth/session.ts';
import type { AppServices } from '../platform/services.tsx';
import { NotFound, RouteError } from '../shell/RouteError.tsx';
import { Shell } from '../shell/Shell.tsx';

/** What every route's `beforeLoad` and loader can reach. */
export interface RouterContext {
  readonly services: AppServices;
}

/**
 * The parents features hang their routes on (`features/<x>/routes.ts`): `rootRoute` for public
 * pages, `appRoute` for everything behind sign-in (inside the shell). `routes.ts` only collects.
 */
export const rootRoute = createRootRouteWithContext<RouterContext>()({
  component: Outlet,
  errorComponent: RouteError,
  notFoundComponent: NotFound,
});

/** Pathless layout of the signed-in app: the session guard and the shell. */
export const appRoute = createRoute({
  getParentRoute: () => rootRoute,
  id: '_app',
  beforeLoad: async ({ context, location }) => {
    const state = await ensureSession(context.services);
    if (state.status !== 'signed-in') {
      // eslint-disable-next-line @typescript-eslint/only-throw-error -- the router's redirect protocol
      throw redirect({ to: '/signin', search: { redirect: location.href } });
    }
    return { session: state.session };
  },
  component: function AppLayout() {
    const { session } = appRoute.useRouteContext();
    return createElement(Shell, { session });
  },
});
