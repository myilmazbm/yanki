// The browser tab's attachment to the app (P17 (g)): `main.tsx` imports every feature's
// `attach.ts` before the first render. Registered after the chat data layer's gate, so it sits
// inside it and runs only while the chat client does.
import { registerShellGate } from '../../platform/lifecycle.ts';
import { TabGate, watchSessionEnd } from './TabNotifier.tsx';

registerShellGate(TabGate);
watchSessionEnd();
