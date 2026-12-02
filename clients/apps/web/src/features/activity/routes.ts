import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import { SectionError } from '../../shell/PartBoundary.tsx';

/** The Activity section's code (also fetched on idle: it works from the local store). */
function load() {
  return import('./activity.lazy.ts');
}

/** Fetches the section's code ahead of its first opening (`shell/conversationParts.ts`). */
export function preloadActivitySection(): Promise<boolean> {
  return load().then(
    () => true,
    () => false,
  );
}

/**
 * `/activity`: the Activity section (the rail's Activity entry, K3). Its screen is a lazy chunk,
 * out of the first load.
 * A section whose code cannot be loaded shows a note in its area and loads when the connection is
 * back (`SectionError`); the rail and the shell stay.
 */
export const activityRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'activity',
  errorComponent: SectionError,
}).lazy(() => load().then((module) => module.Route));
