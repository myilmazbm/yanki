// The file interface's attachment to the app (P17 (g)): `main.tsx` imports every feature's
// `attach.ts` before the first render.
import type { ChatClient } from '@yanki/core';
import { dataLayer } from '../data/attach.ts';
import { idle } from '../shell/lazyPart.ts';
import { filesTrayPart } from './Attach.tsx';
import {
  filesBridge,
  filesWaiting,
  setFilesHost,
  stopFiles,
  UPLOADS_KEY,
  wantFiles,
} from './hand.ts';

// A file dropped outside a drop zone must not make the browser leave the app to open it (T12).
// Only a drag that carries files: a text dragged into a field keeps its default.
for (const type of ['dragover', 'drop'])
  window.addEventListener(type, (event) => {
    if ((event as DragEvent).dataTransfer?.types.includes('Files') === true) event.preventDefault();
  });

// The engine the uploads belong to. A page that left unfinished uploads behind (a reload) loads the
// lazy part at once: it cancels them on the server and says which files to add again.
let client: unknown = null;
let offWaiting: (() => void) | undefined;
let offLevel: (() => void) | undefined;
let asked = false;

/**
 * The uploads part is asked for once, in an idle period, when the node offers files (level 4): an
 * Enter right after the first selection then finds it there (`hand.ts` refuses a send whose files
 * wait for it). Out of the first load; a failure is silent and the part is asked for again when
 * files are first wanted.
 */
function askWhenOffered(running: ChatClient): () => void {
  const check = (): void => {
    if (asked || running.store.getState().featureLevel < 4) return;
    asked = true;
    off();
    void idle().then(filesTrayPart.preload);
  };
  const off = running.store.subscribe(check);
  check();
  return off;
}
dataLayer.state.subscribe((state) => {
  const running = state.phase === 'active' && !state.outdated ? state.client : null;
  if (running === client) return;
  client = running;
  offWaiting?.();
  offWaiting = undefined;
  offLevel?.();
  offLevel = undefined;
  const { kv } = state;
  if (running === null || kv === null) {
    setFilesHost(null);
    return;
  }
  // Files handed over and not yet taken by the lazy part count for the sign-out warning (T12).
  offWaiting = running.addPendingWork(filesWaiting);
  if (!asked) offLevel = askWhenOffered(running);
  setFilesHost({ client: running, kv });
  kv.get(UPLOADS_KEY).then(
    (left) => {
      if (left === undefined) return;
      wantFiles();
      void import('./runtime/runtime.ts').then((module) => {
        module.connectFiles(filesBridge);
        module.filesRuntime();
      });
    },
    () => undefined,
  );
});

// Uploads stop with the engine, before its store closes; a sign-out also removes them on the
// server. After a hand-over the tab that takes over removes them and names the files (their record
// stays in the shared store).
dataLayer.onStopping(stopFiles);
