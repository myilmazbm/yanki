import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';

/**
 * `/chat/new`: find people and start a direct conversation or a group. Under the Chat path, so the
 * rail keeps Chat marked; a static segment, so it wins over `/chat/$conversationId`. Its screen is
 * a lazy chunk, out of the first load.
 */
export const newChatRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'chat/new',
}).lazy(() => import('./new-chat.lazy.ts').then((module) => module.Route));
