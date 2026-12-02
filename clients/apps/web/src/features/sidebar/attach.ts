// "Go to a chat" and its shortcut, reachable from every section of the signed-in app (P20 (gm)):
// `main.tsx` imports every feature's `attach.ts` before the first render. Registered after the
// chat data layer's gate, so it sits inside it and opens only while the chat client runs.
import { registerShellGate } from '../../platform/lifecycle.ts';
import { JumpShortcutGate } from './JumpShortcut.tsx';

registerShellGate(JumpShortcutGate);
