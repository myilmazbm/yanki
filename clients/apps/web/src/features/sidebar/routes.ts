import { createRoute, redirect } from '@tanstack/react-router';
import { appRoute } from '../../router/roots.ts';
import { ChatSection, ConversationPane, NoConversation } from './ChatSection.tsx';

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
 * points here and stays marked for every path below it, `/chat/new` included.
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

/**
 * `/chat/$conversationId`: one conversation in the main pane. Its component is a stand-in until
 * the timeline (m3-web-chat) is put on this route; the list marks the row of this id.
 */
export const conversationRoute = createRoute({
  getParentRoute: () => chatRoute,
  path: '$conversationId',
  component: ConversationPane,
});
