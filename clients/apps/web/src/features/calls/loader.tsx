// The calls' loader in the first load (docs/m5-plan.md T13 and "Dalga 2'nin sırası"). Everything
// about calls (the core's calls entry, the ring, the call window, the header's buttons and the
// band) is one chunk, `calls.lazy.tsx`, imported here in the tab that holds the chat connection,
// after the chat client has started and once the page is idle; only once calls are announced to
// this client's connection (feature level 5 and `callsEnabled`): never below level 5, and not on a
// node without a media node (docs/protocol.md "Düzey 5 (T16)").
// Kept small: what the chunk needs of the first load is handed to it (`startCalls`' context).
// Beside it, at every level, a small chunk (`meeting/unavailable/`, P43 d) removes a meeting's link
// left in the tab, with a sentence, where calls are not announced to this connection (the calls
// chunk does not take the link then, and its secret would stay in the tab's storage).
import { useRouter } from '@tanstack/react-router';
import { useChatSelector } from '@yanki/hooks';
import type { ChatClient, ChatState } from '@yanki/core';
import { useCallback, useEffect, useState } from 'react';
import type { ComponentType, ReactNode } from 'react';
import { useChatClient } from '../../data/index.ts';
import { useServices } from '../../platform/services.tsx';
import { idle } from '../../shell/lazyPart.ts';
import type * as CallsChunk from './calls.lazy.tsx';
import { registerCallSlot } from './slots.tsx';
import type { CallReport } from './window.tsx';

/**
 * The level from which calls exist: `CALLS_FEATURE_LEVEL` of `@yanki/core/calls` (a copy, so the
 * entry stays out of the first load; a test pins it). The store's level is the effective one
 * (`min(announced, supported)`), the core's one gate.
 */
export const CALLS_LEVEL = 5;

/** A chunk that did not load is tried again this much later. */
const RETRY_MS = 30_000;

let sendReport: CallReport | null = null;

/** Where the calls' failures are reported (`attach.ts`: the data layer's error report). */
export function setCallReport(send: CallReport): void {
  sendReport = send;
}

const report: CallReport = (error, context) => sendReport?.(error, context);

let chunk: typeof CallsChunk | null = null;

/** A call runs in this tab (the data layer asks before it hands the app to another tab). */
export function callRunning(): boolean {
  return chunk?.callRunning() ?? false;
}

/**
 * The engine stops: the calls entry ends with it, after leaving its call when `leave` (sign-out,
 * hand-over to another tab); `closeNotices` closes the call notifications it showed.
 */
export function stopCalls(leave: boolean, closeNotices: boolean): Promise<void> {
  return chunk?.stopCalls(leave, closeNotices) ?? Promise.resolve();
}

const callsLevel = (state: ChatState): boolean => state.featureLevel >= CALLS_LEVEL;

/**
 * Calls are announced to this connection, as the calls entry's `available` reads it: the effective
 * level is 5 or more and the connection's `Welcome` says `callsEnabled`. The store changes with
 * every `Welcome` (its level and connection), so the selector is read again then.
 */
const callsAnnounced = (chat: ChatClient, state: ChatState): boolean =>
  callsLevel(state) && chat.ws.welcome?.limits?.callsEnabled === true;

/** The shell gate (`platform/lifecycle.ts`): the shell, and beside it the calls once loaded. */
export function CallsGate({ children }: { readonly children: ReactNode }) {
  const chat = useChatClient();
  const services = useServices();
  const router = useRouter();
  const ready = useChatSelector(callsLevel);
  const announced = useChatSelector(
    useCallback((state: ChatState) => callsAnnounced(chat, state), [chat]),
  );
  // Once announced to this client, the chunk is wanted for good: a reconnect (no Welcome for a
  // while) or a node that stops announcing neither unloads it nor imports and starts it twice; the
  // entry itself goes quiet where calls are not announced.
  const [wantedBy, setWantedBy] = useState<ChatClient | null>(null);
  if (announced && wantedBy !== chat) setWantedBy(chat);
  const wanted = wantedBy === chat;
  const [Root, setRoot] = useState<ComponentType | null>(null);
  const [Unavailable, setUnavailable] = useState<ComponentType | null>(null);
  // Once the page is idle, as small as a part can be (~1.3 kB); it draws nothing until a link is
  // left where meetings do not exist. One that cannot be loaded leaves a link to the next page.
  useEffect(() => {
    void idle()
      .then(() => import('./meeting/unavailable/unavailable.tsx'))
      .then(
        (module) => {
          setUnavailable(() => module.MeetingsUnavailable);
        },
        () => undefined,
      );
  }, []);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (!wanted) return undefined;
    let live = true;
    let retry: ReturnType<typeof setTimeout> | undefined;
    void idle()
      .then(() => import('./calls.lazy.tsx'))
      .then(
        (module) => {
          chunk = module;
          if (!live) return;
          // One entry per running client: it reads the ringing and live calls when created.
          module.startCalls({ chat, services, router, registerCallSlot, report });
          setRoot(() => module.CallsRoot);
        },
        () => {
          if (live)
            retry = setTimeout(() => {
              setAttempt((n) => n + 1);
            }, RETRY_MS);
        },
      );
    return () => {
      live = false;
      clearTimeout(retry);
    };
  }, [chat, services, router, wanted, attempt]);
  return (
    <>
      {children}
      {Root !== null && ready ? <Root /> : null}
      {Unavailable === null ? null : <Unavailable />}
    </>
  );
}
