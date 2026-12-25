// The calls entry of the running chat client (docs/m5-plan.md T12, docs/client-core.md "Aramalar
// (M5)"): created once per signed-in session in the tab that holds the chat connection, after the
// client's `start()` resolved (the loader runs inside the data layer's gate, which draws the shell
// only then); ended by the data layer's stopping hook (`attach.ts`), and by itself when the
// connection closes for good.
import { createCallsClient } from '@yanki/core/calls';
import type { CallsClient, CallsClientOptions } from '@yanki/core/calls';
import type { useRouter } from '@tanstack/react-router';
import type { ChatClient } from '@yanki/core';
import type { ComponentType } from 'react';
import { useSyncExternalStore } from 'react';
import type { AppServices } from '../../platform/services.tsx';
import { consoleLogger } from '../../platform/webPlatform.ts';
import type { CallSlotName, CallSlotProps } from './slots.tsx';
import type { CallReport } from './window.tsx';
import { CallBack, HeaderCalls, LiveBand } from './surfaces/Surfaces.tsx';

/** What the loader hands the chunk (first-load pieces are given, not imported). */
export interface CallsContext {
  readonly chat: ChatClient;
  readonly services: AppServices;
  /**
   * The app's router (from the first load): a clicked missed call opens its conversation; a
   * meeting's start notice goes when the person opens the meeting's conversation.
   */
  readonly router: Pick<ReturnType<typeof useRouter>, 'navigate' | 'subscribe'>;
  /** The first load's slot registry (`slots.tsx`): the chunk draws its buttons and band there. */
  readonly registerCallSlot: (
    name: CallSlotName,
    component: ComponentType<CallSlotProps>,
  ) => () => void;
  /** The application's error report (the data layer's, given by `attach.ts`). */
  readonly report?: CallReport;
}

export interface CallsSession {
  /** Distinct per session (a React key). */
  readonly id: number;
  readonly context: CallsContext;
  readonly calls: CallsClient;
}

let session: CallsSession | null = null;
let sessions = 0;
const listeners = new Set<() => void>();
/** The slot registries the surfaces were registered with. */
const registries = new WeakSet<CallsContext['registerCallSlot']>();
/** Run when a session ends (closing what it showed); registered by the parts that show things. */
const closers = new Set<() => void>();

function changed(): void {
  for (const listener of [...listeners]) listener();
}

/**
 * Creates the calls entry of `context.chat` unless it exists already. `create` is the core's
 * `createCallsClient` (a test gives a fake).
 */
export function startCalls(
  context: CallsContext,
  create: (options: CallsClientOptions) => CallsClient = createCallsClient,
): void {
  if (session?.context.chat === context.chat) return;
  // The surfaces in the conversation's screens (m5-web-surfaces): drawn from the session in place,
  // once per registry (they draw nothing while there is no session or calls are not available).
  if (!registries.has(context.registerCallSlot)) {
    registries.add(context.registerCallSlot);
    context.registerCallSlot('conversation-header', HeaderCalls);
    context.registerCallSlot('conversation-banner', LiveBand);
    context.registerCallSlot('call-back', CallBack);
  }
  // A session of an earlier client that no stopping hook ended (it cannot happen in the app):
  // ended without a leave.
  if (session !== null) void session.calls.dispose();
  const { services } = context;
  const calls = create({
    chat: context.chat,
    baseUrl: services.origin,
    fetch: services.fetch,
    getToken: () => services.auth.getToken(),
    credentials: 'include',
    logger: consoleLogger,
  });
  sessions += 1;
  session = { id: sessions, context, calls };
  changed();
}

/**
 * Ends the calls entry: `leave` first leaves the call this device is in (sign-out, a hand-over to
 * another tab; waits at most the entry's few seconds), `closeNotices` closes the call notifications
 * this page showed (the session is over: the next user of a shared computer does not find them).
 */
export async function stopCalls(leave: boolean, closeNotices: boolean): Promise<void> {
  const ending = session;
  session = null;
  changed();
  if (closeNotices) for (const close of [...closers]) close();
  if (ending !== null) await ending.calls.dispose(leave ? { leave: true } : undefined);
}

/** A call runs on this device: it holds the seat and is not out of it. */
export function callRunning(): boolean {
  const current = session?.calls.getState().current;
  return current !== null && current !== undefined && current.out === undefined;
}

/** `close` runs when a session's notices are closed (see {@link stopCalls}). */
export function onCloseNotices(close: () => void): () => void {
  closers.add(close);
  return () => {
    closers.delete(close);
  };
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

const current = (): CallsSession | null => session;

/** The running session (`null`: none). */
export function useCallsSession(): CallsSession | null {
  return useSyncExternalStore(subscribe, current);
}
