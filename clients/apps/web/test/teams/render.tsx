// Renders a lazily loaded screen of the signed-in app under the route ids its hooks read
// (`/_app/...`), with a hand-driven chat client: the router's real tree needs a session and the
// data layer, which these screen tests do not start.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  Outlet,
  RouterProvider,
} from '@tanstack/react-router';
import type { AnyRoute, RouteComponent } from '@tanstack/react-router';
import { render } from '@testing-library/react';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { UiProvider } from '../../src/ui/index.ts';
import type { FakeChat } from '../nav/fake-chat.ts';

/**
 * `component` at `path` under a pathless `_app` layout (so its route id is `/_app/<path>`), and
 * a stand-in for the conversation route that a channel or a search result opens.
 */
export function renderAt(
  chat: FakeChat,
  path: string,
  url: string,
  component: RouteComponent,
  validateSearch?: (search: Record<string, unknown>) => object,
) {
  const root = createRootRoute();
  const app = createRoute({ getParentRoute: () => root, id: '_app', component: Outlet });
  const screen = createRoute({
    getParentRoute: () => app,
    path,
    component,
    ...(validateSearch === undefined ? {} : { validateSearch }),
  });
  const opened = createRoute({
    getParentRoute: () => app,
    path: 'chat/$conversationId',
    component: () => <p>conversation opened</p>,
  });
  const router = createRouter({
    routeTree: root.addChildren([app.addChildren([screen, opened]) as AnyRoute]),
    history: createMemoryHistory({ initialEntries: [url] }),
  });
  render(
    <UiProvider>
      <ChatClientProvider client={chat.client}>
        <DirectoryProvider cache={chat.directory}>
          <RouterProvider router={router as never} />
        </DirectoryProvider>
      </ChatClientProvider>
    </UiProvider>,
  );
  return router;
}
