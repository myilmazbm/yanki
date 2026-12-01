import { createRouter } from '@tanstack/react-router';
import type { RouterHistory } from '@tanstack/react-router';
import { reportCaughtError } from '../platform/errors.ts';
import type { AppServices } from '../platform/services.tsx';
import { routeTree } from './routes.ts';

export function createAppRouter(services: AppServices, history?: RouterHistory) {
  const router = createRouter({
    routeTree,
    context: { services },
    ...(history === undefined ? {} : { history }),
    defaultPreload: 'intent',
    // A render error caught by any route's error component is reported (platform/errors.ts).
    defaultOnCatch: (error: unknown) => {
      reportCaughtError(error, () => router.state.matches);
    },
  });
  return router;
}

export type AppRouter = ReturnType<typeof createAppRouter>;

declare module '@tanstack/react-router' {
  interface Register {
    router: AppRouter;
  }
}
