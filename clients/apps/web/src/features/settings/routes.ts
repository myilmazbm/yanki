import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';

/**
 * `/settings`: language, theme, notifications, signing out (the rail's Settings entry). Its screen
 * is a lazy chunk, out of the first load.
 */
export const settingsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'settings',
}).lazy(() => import('./settings.lazy.ts').then((module) => module.Route));
