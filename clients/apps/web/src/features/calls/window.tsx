// The call window's place in the calls chunk (docs/m5-plan.md T13).
//
// - The window is drawn while this device has a current call (`CallsState.current`): in it, or out
//   of it until the person closes the note (`dismiss`). It gets the entry and the current call.
// - `openCallWindow(call)` is the one entry point: a call this device just took (an answer, a join,
//   a start) belongs to the window from then on; the window brings itself forward and takes the
//   focus (the person's act).
// - `registerCallWindow(component)` puts the window in place (`room/frame.tsx`, registered when
//   the calls chunk loads; it also does the desktop shell's duties). Nothing is drawn before.
import type { CallsClient, CallView, CurrentCall } from '@yanki/core/calls';
import { useSyncExternalStore } from 'react';
import type { ComponentType } from 'react';

/** Sends a failure of a call to the application's error report (its limits hold). */
export type CallReport = (error: Error, context: Readonly<Record<string, string>>) => void;

export interface CallWindowProps {
  readonly calls: CallsClient;
  readonly current: CurrentCall;
  /**
   * Grows each time `openCallWindow` names this call: the window comes forward and takes the
   * focus then (never on its own: a call that reaches this device otherwise does not move it).
   */
  readonly opened: number;
  /** Where a device that could not be opened is told; the same function for the whole session. */
  readonly report?: CallReport | undefined;
}

interface WindowState {
  readonly component: ComponentType<CallWindowProps> | null;
  /** The call `openCallWindow` named last, and how often it was named. */
  readonly opened: { readonly callId: string; readonly count: number };
}

let windowState: WindowState = { component: null, opened: { callId: '', count: 0 } };
const listeners = new Set<() => void>();

function set(next: Partial<WindowState>): void {
  windowState = { ...windowState, ...next };
  for (const listener of [...listeners]) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

const snapshot = (): WindowState => windowState;

/** The call window (`room/frame.tsx`). */
export function registerCallWindow(component: ComponentType<CallWindowProps>): void {
  set({ component });
}

/** The call this device just took belongs to the call window: it comes forward with the focus. */
export function openCallWindow(call: CallView): void {
  set({ opened: { callId: call.id, count: windowState.opened.count + 1 } });
}

/** Draws the call window for the current call, if there is one. */
export function CallWindowHost({
  calls,
  current: call,
  report,
}: {
  readonly calls: CallsClient;
  readonly current: CurrentCall | null;
  readonly report?: CallReport | undefined;
}) {
  const { component, opened: last } = useSyncExternalStore(subscribe, snapshot);
  if (call === null || component === null) return null;
  const Window = component;
  return (
    <Window
      calls={calls}
      current={call}
      opened={last.callId === call.call.id ? last.count : 0}
      report={report}
    />
  );
}
