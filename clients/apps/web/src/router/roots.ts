import { createRootRouteWithContext, createRoute, Outlet, redirect } from '@tanstack/react-router';
import { createElement } from 'react';
import { ensureSession, prepareSession } from '../platform/session.ts';
import type { AppServices } from '../platform/services.tsx';
import { AppLayout } from '../shell/AppLayout.tsx';
import { AppPending } from '../shell/AppPending.tsx';
import { NotFound, RouteError } from '../shell/RouteError.tsx';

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

/**
 * Pathless layout of the signed-in app: the session guard, the sign-in steps of the lifecycle
 * registry (`platform/lifecycle.ts`), then the shell inside the registered gates.
 */
export const appRoute = createRoute({
  getParentRoute: () => rootRoute,
  id: '_app',
  beforeLoad: async ({ context, location }) => {
    const state = await ensureSession(context.services);
    if (state.status !== 'signed-in') {
      // eslint-disable-next-line @typescript-eslint/only-throw-error -- the router's redirect protocol
      throw redirect({ to: '/signin', search: { redirect: location.href } });
    }
    await prepareSession(context.services, state.session);
    return { session: state.session };
  },
  pendingComponent: AppPending,
  component: function AppRoute() {
    const { session } = appRoute.useRouteContext();
    return createElement(AppLayout, { session });
  },
});
