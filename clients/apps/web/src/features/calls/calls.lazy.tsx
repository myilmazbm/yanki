// The calls chunk (docs/m5-plan.md T13, "Dalga 2'nin sırası"): loaded once the page is idle in the
// tab that holds the chat connection, at feature level 5 (`loader.tsx`). It holds the core's calls
// entry, the ring (`ring/`), the call window's place (`window.tsx`) and, from the next packages, the
// conversation header's buttons and the "live, join" band, drawn through the first load's slots
// (`CallsContext.registerCallSlot`, registered in `startCalls`' caller's context).
export { CallsRoot } from './root.tsx';
export { callRunning, startCalls, stopCalls } from './session.ts';
export type { CallsContext } from './session.ts';
export { openCallWindow, registerCallWindow } from './window.tsx';
export type { CallWindowProps } from './window.tsx';
