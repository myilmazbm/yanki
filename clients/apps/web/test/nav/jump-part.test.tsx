// "Go to a chat" is a lazy part (features/sidebar/parts.ts). While a request waits for its code,
// Enter is held (a name typed into the writing field meanwhile is not sent); when the code cannot
// be loaded, the note's retry loads it without opening the dialog, and the shortcut pressed while
// the note shows tries again and opens it.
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
import type { ComponentType } from 'react';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { setChunkProbe } from '../../src/shell/chunks.ts';
import { shellMessages } from '../../src/shell/messages.ts';
import { JumpShortcutGate } from '../../src/features/sidebar/JumpShortcut.tsx';
import { jumpMessages } from '../../src/features/sidebar/jump/messages.ts';
import { FakeChat, providers } from '../timeline/chat.tsx';

interface DialogProps {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  openConversation: (conversationId: string) => void;
}

/** The dialog's import, as the test wants it: failing, waiting, or the real module. */
const code = vi.hoisted(() => ({
  calls: 0,
  fail: false,
  hold: null as Promise<void> | null,
  /** A part never loaded yet (a part keeps its loaded code for the page's life). */
  reset: (): void => undefined,
}));

vi.mock('../../src/features/sidebar/parts.ts', async () => {
  const { createElement } = await import('react');
  const { lazyPart } = await import('../../src/shell/lazyPart.ts');
  const make = () =>
    lazyPart('JumpDialog', async (): Promise<ComponentType<DialogProps>> => {
      code.calls += 1;
      if (code.hold !== null) await code.hold;
      if (code.fail)
        throw new TypeError(
          'Failed to fetch dynamically imported module: http://localhost:3000/assets/JumpDialog-x1.js',
        );
      return (await import('../../src/features/sidebar/JumpDialog.tsx')).JumpDialog;
    });
  let current = make();
  code.reset = () => {
    current = make();
  };
  return {
    jumpDialogPart: {
      Component: (props: DialogProps) => createElement(current.Component, props),
      preload: () => current.preload(),
    },
  };
});

// The module's first transform is slow; warmed once so the tests' waits are the part's.
beforeAll(async () => {
  await import('../../src/features/sidebar/JumpDialog.tsx');
});

const t = createTranslator(jumpMessages, 'tr');
const shell = createTranslator(shellMessages, 'tr');
let undo: (() => void)[] = [];
const sent = vi.fn();

beforeEach(() => {
  window.scrollTo = () => undefined;
  code.reset();
  code.calls = 0;
  code.fail = false;
  code.hold = null;
  sent.mockClear();
  // A failed import is the network's (the server still serves this version).
  undo.push(
    setChunkProbe({
      online: () => true,
      currentEntry: () => '/assets/index-a.js',
      serverEntry: () => Promise.resolve('/assets/index-a.js'),
      partGone: () => Promise.resolve(false),
    }),
  );
  // React reports caught render errors on the console; the tests look at the screen.
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
});
afterEach(() => {
  cleanup();
  for (const step of undo) step();
  undo = [];
  vi.restoreAllMocks();
});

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
        <textarea
          aria-label="field"
          onKeyDown={(event) => {
            if (event.key === 'Enter') sent();
          }}
        />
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

const jumpField = () => screen.queryByRole('combobox', { name: t('jumpField') });

/** Presses `key` on `target`; awaited, so a part that suspends inside it is let through. */
async function press(target: Element, key: string, ctrlKey = true): Promise<void> {
  await act(async () => {
    fireEvent.keyDown(target, { key, ctrlKey });
    await Promise.resolve();
  });
}

test('Enter is held while the dialog waits for its code; the dialog opens once it is there', async () => {
  let release = (): void => undefined;
  code.hold = new Promise((resolve) => {
    release = resolve;
  });
  renderGate();
  const field = await screen.findByRole('textbox', { name: 'field' });

  await press(field, 'g');
  await press(field, 'Enter', false);
  expect(sent).not.toHaveBeenCalled();
  expect(jumpField()).toBeNull();

  await act(async () => {
    release();
    await Promise.resolve();
  });
  expect(await screen.findByRole('combobox', { name: t('jumpField') })).toBeDefined();
  // Not waiting any more: Enter is the field's again.
  await press(field, 'Enter', false);
  expect(sent).toHaveBeenCalledTimes(1);
});

test('code that failed: the retry loads it closed, the shortcut on the note opens it', async () => {
  code.fail = true;
  renderGate();
  const field = await screen.findByRole('textbox', { name: 'field' });

  await press(field, 'g');
  await screen.findByText(shell('partFailed'));
  expect(jumpField()).toBeNull();

  // The note's retry loads the code and does not open the dialog.
  code.fail = false;
  const before = code.calls;
  act(() => {
    screen.getByRole('button', { name: shell('retry') }).click();
  });
  await waitFor(() => {
    expect(screen.queryByText(shell('partFailed'))).toBeNull();
  });
  expect(code.calls).toBeGreaterThan(before);
  expect(jumpField()).toBeNull();
  await press(field, 'g');
  expect(await screen.findByRole('combobox', { name: t('jumpField') })).toBeDefined();
});

test('code that failed: the shortcut pressed while the note shows tries again and opens it', async () => {
  code.fail = true;
  renderGate();
  const field = await screen.findByRole('textbox', { name: 'field' });

  await press(field, 'g');
  await screen.findByText(shell('partFailed'));

  code.fail = false;
  await press(field, 'g');
  expect(await screen.findByRole('combobox', { name: t('jumpField') })).toBeDefined();
  expect(screen.queryByText(shell('partFailed'))).toBeNull();
});
