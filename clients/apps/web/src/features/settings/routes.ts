import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import { SettingsPage } from './SettingsPage.tsx';

/** `/settings`: language, theme, notifications, signing out (the rail's Settings entry). */
export const settingsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'settings',
  component: SettingsPage,
});
