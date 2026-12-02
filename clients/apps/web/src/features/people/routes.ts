import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import { SectionError } from '../../shell/PartBoundary.tsx';

/**
 * `/chat/new`: find people and start a direct conversation or a group. Under the Chat path, so the
 * rail keeps Chat marked; a static segment, so it wins over `/chat/$conversationId`. Its screen is
 * a lazy chunk, out of the first load.
 * A section whose code cannot be loaded shows a note in its area and loads when the connection is
 * back (`SectionError`); the rail and the shell stay.
 */
export const newChatRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'chat/new',
  errorComponent: SectionError,
}).lazy(() => import('./new-chat.lazy.ts').then((module) => module.Route));
