// The call window's place in the calls chunk (docs/m5-plan.md T13; `m5-web-call` fills it).
//
// - The window is drawn while this device has a current call (`CallsState.current`): in it, or out
//   of it until the person closes the note (`dismiss`). It gets the entry and the current call.
// - `openCallWindow(call)` is the one entry point: a call this device just took (an answer, a join,
//   a start) belongs to the window from then on; the window brings itself forward and takes the
//   focus (the person's act).
// - `registerCallWindow(component)` puts the real window in place of the stand-in below.
// - The window tells the desktop shell the call it is in (`desktopSetInCall`: the updater waits,
//   the tray's Quit asks) and leaves the call on the shell's `leave` event (the application ends in
//   a moment).
import type { CallsClient, CallView, CurrentCall } from '@yanki/core/calls';
import { useEffect, useRef, useSyncExternalStore } from 'react';
import type { ComponentType } from 'react';
import { useConversation, useConversationName } from '../../data/index.ts';
import { desktopSetInCall, onDesktopCall } from '../../platform/desktopCall.ts';
import { Button, useT } from '../../ui/index.ts';
import { IncomingCallNote } from '../../ui/call/IncomingCall.tsx';
import { callsMessages } from './messages.ts';

export interface CallWindowProps {
  readonly calls: CallsClient;
  readonly current: CurrentCall;
  /**
   * Grows each time `openCallWindow` names this call: the window comes forward and takes the
   * focus then (never on its own: a call that reaches this device otherwise does not move it).
   */
  readonly opened: number;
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

/** The real call window (`m5-web-call`) in place of the stand-in. */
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
}: {
  readonly calls: CallsClient;
  readonly current: CurrentCall | null;
}) {
  const { component, opened: last } = useSyncExternalStore(subscribe, snapshot);
  if (call === null) return null;
  const Window = component ?? CallWindowStandIn;
  return (
    <Window calls={calls} current={call} opened={last.callId === call.call.id ? last.count : 0} />
  );
}

/**
 * STAND-IN, replaced by `m5-web-call` (`registerCallWindow`): the conversation's name, one
 * sentence and Leave; no media is connected. It already does what the window owes the shell.
 */
export function CallWindowStandIn({ calls, current, opened: openedCount }: CallWindowProps) {
  const t = useT(callsMessages);
  const view = useConversation(current.call.conversationId);
  const name = useConversationName(view);
  const leave = useRef<HTMLButtonElement>(null);
  const id = current.call.id;
  const inCall = current.out === undefined;

  // The shell's word: the updater waits and the tray's Quit asks while this device is in a call.
  useEffect(() => {
    if (!inCall) return undefined;
    desktopSetInCall(id);
    return () => {
      desktopSetInCall(null);
    };
  }, [id, inCall]);

  // The application ends in a moment (Quit, the session's end): leave first.
  useEffect(() => {
    if (!inCall) return undefined;
    return onDesktopCall((event) => {
      if (event.action === 'leave') void calls.leave(id);
    });
  }, [calls, id, inCall]);

  useEffect(() => {
    if (openedCount > 0) leave.current?.focus();
  }, [openedCount]);

  const title = current.call.conversationId === undefined ? t('untitledCall') : name;
  const out = current.out;
  const text =
    out === undefined
      ? t('standInBody')
      : t(
          out === 'elsewhere'
            ? 'outElsewhere'
            : out === 'removed'
              ? 'outRemoved'
              : out === 'signed-out'
                ? 'outSignedOut'
                : 'outEnded',
        );
  return (
    <IncomingCallNote
      title={title}
      actions={
        out === undefined ? (
          <Button
            ref={leave}
            variant="danger"
            size="sm"
            onClick={() => {
              void calls.leave(id);
            }}
          >
            {t('standInLeave')}
          </Button>
        ) : (
          <Button
            ref={leave}
            size="sm"
            onClick={() => {
              calls.dismiss();
            }}
          >
            {t('dismiss')}
          </Button>
        )
      }
    >
      {text}
    </IncomingCallNote>
  );
}
