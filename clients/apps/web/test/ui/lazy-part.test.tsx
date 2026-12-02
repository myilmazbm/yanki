// A lazy part that cannot be loaded (P20 (fy)): its boundary shows the note in its place and the
// rest of the screen stays; the import is tried again (React's own `lazy` would keep the failure)
// when the connection state returns to open, without a reload. A proven new version and a bug of
// the feature are not the boundary's: they go on to the route's boundary as before.
import { act, cleanup, render, screen } from '@testing-library/react';
import { createTranslator } from '@yanki/i18n';
import { Component, Suspense, useState } from 'react';
import type { ComponentType, ReactNode } from 'react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { registerConnectionSource } from '../../src/platform/connection.ts';
import type { ConnectionState } from '../../src/platform/connection.ts';
import { setChunkProbe } from '../../src/shell/chunks.ts';
import type { ChunkProbe } from '../../src/shell/chunks.ts';
import { lazyPart } from '../../src/shell/lazyPart.ts';
import { shellMessages } from '../../src/shell/messages.ts';
import { PartBoundary } from '../../src/shell/PartBoundary.tsx';
import { UiProvider } from '../../src/ui/index.ts';

const t = createTranslator(shellMessages, 'tr');

function chunkError(): Error {
  return new TypeError(
    'Failed to fetch dynamically imported module: http://localhost:3000/assets/Part-x1.js',
  );
}

const probe = (patch: Partial<ChunkProbe>): ChunkProbe => ({
  online: () => true,
  currentEntry: () => '/assets/index-a.js',
  serverEntry: () => Promise.resolve('/assets/index-a.js'),
  partGone: () => Promise.resolve(false),
  ...patch,
});

let state: ConnectionState = 'online';
const listeners = new Set<() => void>();
let undo: (() => void)[] = [];

/** Changes the connection state; awaited, so a suspended part's retry is let through. */
async function setConnection(next: ConnectionState): Promise<void> {
  state = next;
  await act(async () => {
    for (const listener of listeners) listener();
    await Promise.resolve();
  });
}

beforeEach(() => {
  state = 'online';
  undo.push(
    registerConnectionSource({
      getState: () => state,
      subscribe: (listener) => {
        listeners.add(listener);
        return () => listeners.delete(listener);
      },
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

/** What the route's boundary would show: the error went past the part's boundary. */
class RouteBoundary extends Component<{ children: ReactNode }, { error: unknown }> {
  override state = { error: null as unknown };
  static getDerivedStateFromError(error: unknown) {
    return { error };
  }
  override render() {
    return this.state.error === null ? this.props.children : <p>route error</p>;
  }
}

/** A screen with the part in a boundary; awaited (React lets a suspended part go only so). */
async function screenWith(Part: ComponentType): Promise<void> {
  await act(async () => {
    render(
      <UiProvider>
        <RouteBoundary>
          <p>the timeline</p>
          <PartBoundary>
            <Suspense fallback={null}>
              <Part />
            </Suspense>
          </PartBoundary>
        </RouteBoundary>
      </UiProvider>,
    );
    await Promise.resolve();
  });
}

test('a part the network did not bring: a note in place, loaded again when the connection is back', async () => {
  undo.push(setChunkProbe(probe({ online: () => false })));
  let calls = 0;
  const part = lazyPart('Reactions', () => {
    calls += 1;
    return calls === 1 ? Promise.reject(chunkError()) : Promise.resolve(() => <p>the picker</p>);
  });
  await screenWith(part.Component);
  await screen.findByText(t('partFailed'));
  expect(screen.getByText('the timeline')).toBeDefined();
  expect(screen.queryByText('route error')).toBeNull();
  expect(screen.queryByText(t('chunkFailed'))).toBeNull();

  // Re-renders while the connection is still down do not import in a loop.
  await setConnection('offline');
  await setConnection('connecting');
  expect(calls).toBe(1);

  // The connection is open again: the same page imports the part again and draws it.
  await setConnection('online');
  await screen.findByText('the picker');
  expect(calls).toBe(2);
  expect(screen.queryByText(t('partFailed'))).toBeNull();
});

test('a part that is gone after an upgrade, and a bug of a feature, go on to the route', async () => {
  undo.push(setChunkProbe(probe({ serverEntry: () => Promise.resolve('/assets/index-b.js') })));
  const gone = lazyPart('Gone', () => Promise.reject(chunkError()));
  await screenWith(gone.Component);
  await screen.findByText('route error');
  cleanup();

  function Broken(): ReactNode {
    throw new Error('a bug');
  }
  await screenWith(Broken);
  await screen.findByText('route error');
  expect(screen.queryByText(t('partFailed'))).toBeNull();
});

test('a dialog whose code failed closes: the retry loads it and never opens it by itself', async () => {
  undo.push(setChunkProbe(probe({ online: () => false })));
  let calls = 0;
  const part = lazyPart('Dialog', () => {
    calls += 1;
    return calls === 1
      ? Promise.reject(chunkError())
      : Promise.resolve(({ open }: { open: boolean }) => <p>{open ? 'dialog open' : 'closed'}</p>);
  });
  const Dialog = part.Component;
  const dismissed = vi.fn();
  function Site() {
    const [open, setOpen] = useState(true);
    return (
      <PartBoundary
        onFailed={() => {
          setOpen(false);
        }}
        onDismiss={dismissed}
      >
        <Suspense fallback={null}>
          <Dialog open={open} />
        </Suspense>
      </PartBoundary>
    );
  }
  await screenWith(Site);
  await screen.findByText(t('partFailed'));
  // A note that stands in for a dialog or a pane can be closed.
  screen.getByRole('button', { name: t('dismiss') }).click();
  expect(dismissed).toHaveBeenCalledTimes(1);

  await setConnection('offline');
  await setConnection('online');
  await screen.findByText('closed');
  expect(calls).toBe(2);
  expect(screen.queryByText('dialog open')).toBeNull();
});
