// A row's dialog whose code cannot be loaded: its note floats over the page, so it can be closed.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createTranslator } from '@yanki/i18n';
import { afterEach, expect, test, vi } from 'vitest';
import { KeptParts } from '../../src/features/timeline/kept.tsx';
import { openRowDialog } from '../../src/features/timeline/RowDialog.tsx';
import { setChunkProbe } from '../../src/shell/chunks.ts';
import { lazyPart } from '../../src/shell/lazyPart.ts';
import { shellMessages } from '../../src/shell/messages.ts';
import { CONVERSATION, FakeChat, providers } from './chat.tsx';

const t = createTranslator(shellMessages, 'tr');

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

test('the note of a dialog that did not load is closed by the person; the list takes the focus', async () => {
  const undo = setChunkProbe({
    online: () => false,
    currentEntry: () => '/assets/index-a.js',
    serverEntry: () => Promise.resolve('/assets/index-a.js'),
    partGone: () => Promise.resolve(false),
  });
  // React reports caught render errors on the console; the test looks at the screen.
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
  const Dialog = lazyPart('Dialog', () =>
    Promise.reject(
      new TypeError(
        'Failed to fetch dynamically imported module: http://localhost:3000/assets/Dialog-x1.js',
      ),
    ),
  ).Component;
  render(
    <>
      <div role="feed" aria-label="list" tabIndex={-1} />
      <KeptParts conversationId={CONVERSATION} />
    </>,
    { wrapper: providers(new FakeChat()) },
  );
  const feed = screen.getByRole('feed');
  await act(async () => {
    openRowDialog({
      conversationId: CONVERSATION,
      from: feed,
      onOpenChange: () => undefined,
      draw: () => <Dialog />,
    });
    await Promise.resolve();
  });
  await screen.findByText(t('partFailed'));

  await userEvent.click(screen.getByRole('button', { name: t('dismiss') }));
  expect(screen.queryByText(t('partFailed'))).toBeNull();
  await waitFor(() => {
    expect(document.activeElement).toBe(feed);
  });
  undo();
});
