// The file interface's attachment to the app (P17 (g)): `main.tsx` imports every feature's
// `attach.ts` before the first render.
import { dataLayer } from '../data/attach.ts';
import { filesBridge, setFilesHost, stopFiles, UPLOADS_KEY, wantFiles } from './hand.ts';

// A file dropped outside a drop zone must not make the browser leave the app to open it (T12).
// Only a drag that carries files: a text dragged into a field keeps its default.
for (const type of ['dragover', 'drop'])
  window.addEventListener(type, (event) => {
    if ((event as DragEvent).dataTransfer?.types.includes('Files') === true) event.preventDefault();
  });

// The engine the uploads belong to. A page that left unfinished uploads behind (a reload) loads the
// lazy part at once: it cancels them on the server and says which files to add again.
let client: unknown = null;
dataLayer.state.subscribe((state) => {
  const running = state.phase === 'active' && !state.outdated ? state.client : null;
  if (running === client) return;
  client = running;
  const { kv, drafts } = state;
  if (running === null || kv === null || drafts === null) {
    setFilesHost(null);
    return;
  }
  setFilesHost({ client: running, kv, drafts });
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

// Uploads stop with the engine, before its store closes; a sign-out and a hand-over to another tab
// also remove them on the server.
dataLayer.onStopping(stopFiles);
