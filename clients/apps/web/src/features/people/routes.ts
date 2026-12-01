import { createRoute } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import { NewChatPage } from './NewChatPage.tsx';

/**
 * `/chat/new`: find people and start a direct conversation or a group. Under the Chat path, so the
 * rail keeps Chat marked; a static segment, so it wins over `/chat/$conversationId`.
 */
export const newChatRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'chat/new',
  component: NewChatPage,
});
