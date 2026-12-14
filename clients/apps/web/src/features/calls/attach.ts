// The calls' attachment to the app (P17 (g), docs/m5-plan.md T13): `main.tsx` imports every
// feature's `attach.ts` before the first render. Registered after the chat data layer's gate, so
// the calls sit inside it and run only in the tab that holds the chat connection.
import { dataLayer } from '../../data/attach.ts';
import { registerShellGate } from '../../platform/lifecycle.ts';
import { callRunning, CallsGate, stopCalls } from './loader.tsx';

registerShellGate(CallsGate);
// The calls entry ends with the engine, before its connection and store close: on a sign-out and
// on a hand-over to another tab it leaves its call first; a session that ended (revoked, expired)
// needs no leave (the server takes the seat out, P1) and closes the call notices like a sign-out.
dataLayer.onStopping((_cancel, why) =>
  stopCalls(why === 'sign-out' || why === 'hand-over', why === 'sign-out' || why === 'session-end'),
);
// While a call runs here another tab's "use here" asks its person first (activeTab.ts).
dataLayer.setCallCheck(callRunning);
