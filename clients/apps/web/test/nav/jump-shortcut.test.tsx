// Control+K opens "Go to a chat" from every section (P20 (gm)): the shortcut is a shell gate, not
// the Chat list's; a text field and an open dialog keep the key.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  Outlet,
  RouterProvider,
} from '@tanstack/react-router';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { JumpShortcutGate } from '../../src/features/sidebar/JumpShortcut.tsx';
import { sidebarMessages } from '../../src/features/sidebar/messages.ts';
import { FakeChat, providers } from '../timeline/chat.tsx';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

const t = createTranslator(sidebarMessages, 'tr');

test('Control+K opens the dialog on the Activity section; not from a text field or a dialog', async () => {
  const root = createRootRoute({
    component: () => (
      <JumpShortcutGate>
        <Outlet />
      </JumpShortcutGate>
    ),
  });
  const activity = createRoute({
    getParentRoute: () => root,
    path: 'activity',
    component: () => (
      <main>
        <textarea aria-label="field" />
        <div role="dialog" aria-label="open dialog">
          <button type="button">inside</button>
        </div>
      </main>
    ),
  });
  const router = createRouter({
    routeTree: root.addChildren([activity]),
    history: createMemoryHistory({ initialEntries: ['/activity'] }),
  });
  const Providers = providers(new FakeChat());
  render(
    <Providers>
      <RouterProvider router={router} />
    </Providers>,
  );
  const field = await screen.findByRole('textbox', { name: 'field' });
  const press = (target: Element) => {
    act(() => {
      fireEvent.keyDown(target, { key: 'k', ctrlKey: true });
    });
  };

  press(field);
  press(screen.getByRole('button', { name: 'inside' }));
  expect(screen.queryByRole('combobox', { name: t('jumpField') })).toBeNull();

  press(document.body);
  expect(await screen.findByRole('combobox', { name: t('jumpField') })).toBeDefined();
});
