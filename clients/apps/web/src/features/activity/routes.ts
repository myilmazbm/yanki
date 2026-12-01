import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';

/**
 * `/activity`: the Activity section (the rail's Activity entry, K3). Its screen is a lazy chunk,
 * out of the first load.
 */
export const activityRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'activity',
}).lazy(() => import('./activity.lazy.ts').then((module) => module.Route));
