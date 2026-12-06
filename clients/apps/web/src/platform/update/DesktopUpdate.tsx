// The desktop application's update note (docs/m4-plan.md T5, K4): a small, quiet note in a corner of the window, only
// inside the desktop shell, loaded only when the shell reports an update state worth showing (desktopBridge.ts
// imports this chunk then; a browser never fetches it). It is a status, never a dialog: it takes no focus and asks
// for nothing. What it shows is the shell's state as the shell reports it; the page cannot change what is installed.
import { createRoot } from 'react-dom/client';
import type { Root } from 'react-dom/client';
import { useSyncExternalStore } from 'react';
import { Banner, UiProvider, useT } from '../../ui/index.ts';
import { updateMessages } from './messages.ts';

/** The shell's update state (`desktop_update_status`, the `desktop://update` event). */
export interface UpdateStatus {
  readonly state: string;
  readonly currentVersion: string;
  readonly version?: string;
}

/** The states the note shows; any other state hides it. */
const SHOWN = ['available', 'downloading', 'ready', 'restarting', 'updated'] as const;
type Shown = (typeof SHOWN)[number];

function isShown(state: string): state is Shown {
  return (SHOWN as readonly string[]).includes(state);
}

let current: { state: Shown; version: string } | null = null;
/** States the user closed the note for (a note once closed does not come back for the same state and version). */
const dismissed = new Set<string>();
const listeners = new Set<() => void>();
let root: Root | null = null;

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

function snapshot() {
  return current;
}

function Note() {
  const t = useT(updateMessages);
  const shown = useSyncExternalStore(subscribe, snapshot);
  if (shown === null || dismissed.has(`${shown.state}:${shown.version}`)) return null;
  // While the update is under way the note stays; what only informs can be closed.
  const text = t(shown.state, { version: shown.version });
  // While the update is under way the note stays; what only informs can be closed.
  if (shown.state !== 'available' && shown.state !== 'updated')
    return (
      <div className="pointer-events-auto max-w-md">
        <Banner tone="info">{text}</Banner>
      </div>
    );
  const key = `${shown.state}:${shown.version}`;
  return (
    <div className="pointer-events-auto max-w-md">
      <Banner
        tone="info"
        onDismiss={() => {
          dismissed.add(key);
          current = null;
          listeners.forEach((l) => {
            l();
          });
        }}
      >
        {text}
      </Banner>
    </div>
  );
}

/** Shows (or hides) the note for the shell's state; mounts its own small root at the first call. */
export function showDesktopUpdate(status: UpdateStatus): void {
  if (isShown(status.state)) {
    current = { state: status.state, version: status.version ?? status.currentVersion };
  } else if (current?.state !== 'updated') {
    // "Updated" stays until it is closed: the shell's next look (minutes after the start) must not take it away.
    current = null;
  }
  if (root === null && current !== null) {
    const container = document.createElement('div');
    container.dataset.desktopUpdate = '';
    container.className =
      'pointer-events-none fixed bottom-3 end-3 z-(--yk-z-toast) flex flex-col items-end';
    document.body.append(container);
    root = createRoot(container);
    root.render(
      <UiProvider>
        <Note />
      </UiProvider>,
    );
  }
  listeners.forEach((l) => {
    l();
  });
}
