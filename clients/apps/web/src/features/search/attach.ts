// The search shortcut, reachable from every screen of the signed-in app (K9): `main.tsx` imports
// every feature's `attach.ts` before the first render. A shell gate (inside the chat data layer's
// gate) listens for the keys and opens the search screen, which is a lazy chunk.
import { registerShellGate } from '../../platform/lifecycle.ts';
import { SearchShortcutGate } from './SearchShortcut.tsx';

registerShellGate(SearchShortcutGate);
