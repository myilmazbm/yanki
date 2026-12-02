// Control+K opens "Go to a chat" from every section (P20 (gm)): the shortcut is a shell gate, not
// the Chat list's; a text field and an open dialog keep the key. Control+G (P20 (ha) 3) opens it
// from the writing fields too and is never left to the browser there; a dialog keeps it.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  Outlet,
  RouterProvider,
} from '@tanstack/react-router';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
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

function renderGate() {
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
        <aside aria-label="thread">
          <textarea aria-label="reply field" />
        </aside>
        <div role="dialog" aria-label="open dialog">
          <button type="button">inside</button>
          <input aria-label="dialog field" />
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
}

/** Presses Ctrl+`key` on `target`; `true` when the browser would still get it (not prevented). */
function press(target: Element, key: 'k' | 'g'): boolean {
  let browserGetsIt = true;
  act(() => {
    browserGetsIt = fireEvent.keyDown(target, { key, ctrlKey: true });
  });
  return browserGetsIt;
}

const jumpField = () => screen.queryByRole('combobox', { name: t('jumpField') });

test('Control+K opens the dialog on the Activity section; not from a text field or a dialog', async () => {
  renderGate();
  const field = await screen.findByRole('textbox', { name: 'field' });

  expect(press(field, 'k')).toBe(true);
  expect(press(screen.getByRole('button', { name: 'inside' }), 'k')).toBe(true);
  expect(jumpField()).toBeNull();

  expect(press(document.body, 'k')).toBe(false);
  expect(await screen.findByRole('combobox', { name: t('jumpField') })).toBeDefined();
});

test('Control+G opens it from the message field and the thread field; a dialog keeps it, and the browser gets it nowhere', async () => {
  renderGate();
  const field = await screen.findByRole('textbox', { name: 'field' });

  // Inside a dialog: nothing opens, and the browser's "find next" does not run either.
  expect(press(screen.getByRole('textbox', { name: 'dialog field' }), 'g')).toBe(false);
  expect(press(screen.getByRole('button', { name: 'inside' }), 'g')).toBe(false);
  expect(jumpField()).toBeNull();

  expect(press(field, 'g')).toBe(false);
  expect(await screen.findByRole('combobox', { name: t('jumpField') })).toBeDefined();
  // The open "Go to a chat" is a dialog itself: the key does nothing there.
  expect(press(screen.getByRole('combobox', { name: t('jumpField') }), 'g')).toBe(false);
  expect(screen.getAllByRole('combobox', { name: t('jumpField') })).toHaveLength(1);
  act(() => {
    fireEvent.keyDown(screen.getByRole('combobox', { name: t('jumpField') }), { key: 'Escape' });
  });
  await waitFor(() => {
    expect(jumpField()).toBeNull();
  });

  expect(press(screen.getByRole('textbox', { name: 'reply field' }), 'g')).toBe(false);
  expect(await screen.findByRole('combobox', { name: t('jumpField') })).toBeDefined();
});
