import { createRoute, redirect } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import { ChatSection, NoConversation } from './ChatSection.tsx';

/** `/`: the app opens on the Chat section. */
export const homeRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/',
  beforeLoad: () => {
    // eslint-disable-next-line @typescript-eslint/only-throw-error -- the router's redirect protocol
    throw redirect({ to: '/chat', replace: true });
  },
});

/**
 * `/chat`: the Chat section (the conversation list beside the main pane). The rail's Chat entry
 * points here and stays marked for every path below it, `/chat/new` included. The open
 * conversation (`/chat/$conversationId`) is a child route the shell defines
 * (`shell/conversationRoute.ts`): it joins the timeline and the writing field, which this feature
 * may not import.
 */
export const chatRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'chat',
  component: ChatSection,
});

/** `/chat` with nothing open. */
export const chatIndexRoute = createRoute({
  getParentRoute: () => chatRoute,
  path: '/',
  component: NoConversation,
});
