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
import userEvent from '@testing-library/user-event';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeAll, beforeEach, expect, test } from 'vitest';
import { JumpShortcutGate } from '../../src/features/sidebar/JumpShortcut.tsx';
import { jumpDialogPart } from '../../src/features/sidebar/parts.ts';
import { jumpMessages } from '../../src/features/sidebar/jump/messages.ts';
import { FakeChat, providers } from '../timeline/chat.tsx';

// The dialog is a lazy part; the app fetches it on idle. Loaded once here, so the first test's
// wait is not the transform of its module.
beforeAll(async () => {
  await jumpDialogPart.preload();
});
beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

const t = createTranslator(jumpMessages, 'tr');

function renderGate(chat = new FakeChat()) {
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
  const chatRoute = createRoute({
    getParentRoute: () => root,
    path: 'chat/$conversationId',
    component: () => <main aria-label="open chat" />,
  });
  const router = createRouter({
    routeTree: root.addChildren([activity, chatRoute]),
    history: createMemoryHistory({ initialEntries: ['/activity'] }),
  });
  const Providers = providers(chat);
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

test('the dialog opens empty after a jump, by Enter or by a click (K02)', async () => {
  const chat = new FakeChat();
  chat.patch({ type: 'group', title: 'Proje' });
  renderGate(chat);
  await screen.findByRole('textbox', { name: 'field' });
  const user = userEvent.setup();

  for (const choose of ['enter', 'click'] as const) {
    expect(press(document.body, 'g')).toBe(false);
    const field = await screen.findByRole('combobox', { name: t('jumpField') });
    expect((field as HTMLInputElement).value).toBe('');
    await user.type(field, 'pro');
    const option = await screen.findByRole('option', { name: 'Proje' });
    if (choose === 'enter') await user.keyboard('{Enter}');
    else await user.click(option);
    await screen.findByRole('main', { name: 'open chat' });
    await waitFor(() => {
      expect(jumpField()).toBeNull();
    });
  }
  expect(press(document.body, 'g')).toBe(false);
  const field = await screen.findByRole('combobox', { name: t('jumpField') });
  expect((field as HTMLInputElement).value).toBe('');
});
