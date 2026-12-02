import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import { SectionError } from '../../shell/PartBoundary.tsx';

/** The Settings section's code (also fetched on idle: it works without the server). */
function load() {
  return import('./settings.lazy.ts');
}

/** Fetches the section's code ahead of its first opening (`shell/conversationParts.ts`). */
export function preloadSettingsSection(): Promise<boolean> {
  return load().then(
    () => true,
    () => false,
  );
}

/**
 * `/settings`: language, theme, notifications, signing out (the rail's Settings entry). Its screen
 * is a lazy chunk, out of the first load.
 * A section whose code cannot be loaded shows a note in its area and loads when the connection is
 * back (`SectionError`); the rail and the shell stay.
 */
export const settingsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'settings',
  errorComponent: SectionError,
}).lazy(() => load().then((module) => module.Route));
