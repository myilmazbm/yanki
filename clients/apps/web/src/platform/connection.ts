import type { NetworkMonitor } from '@yanki/core';
import { useSyncExternalStore } from 'react';

/**
 * What the shell's connection indicator shows: `online` (nothing shown), `connecting` (the
 * realtime connection is being opened or resumed) or `offline` (no network).
 */
export type ConnectionState = 'online' | 'connecting' | 'offline';

/** Something that knows the connection state. */
export interface ConnectionSource {
  getState(): ConnectionState;
  /** `listener` is called after the state may have changed. Returns the unsubscribe function. */
  subscribe(listener: () => void): () => void;
}

/** Until `main.tsx` starts the network source (and in tests): always online. */
const alwaysOnline: ConnectionSource = {
  getState: () => 'online',
  subscribe: () => () => undefined,
};

let fallback: ConnectionSource = alwaysOnline;
let registered: ConnectionSource | null = null;
const listeners = new Set<() => void>();
let detach: (() => void) | null = null;

function current(): ConnectionSource {
  return registered ?? fallback;
}

function notify(): void {
  for (const listener of listeners) listener();
}

/** Listens to the source in effect, only while someone listens here. */
function reattach(): void {
  detach?.();
  detach = listeners.size === 0 ? null : current().subscribe(notify);
}

function subscribeConnection(listener: () => void): () => void {
  listeners.add(listener);
  if (listeners.size === 1) reattach();
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0) reattach();
  };
}

export function getConnectionState(): ConnectionState {
  return current().getState();
}

export function useConnectionState(): ConnectionState {
  return useSyncExternalStore(subscribeConnection, getConnectionState);
}

/** The browser's network signal as a source: online or offline, never connecting. */
export function networkConnectionSource(network: NetworkMonitor): ConnectionSource {
  return {
    getState: () => (network.online ? 'online' : 'offline'),
    subscribe: (listener) =>
      network.subscribe(() => {
        listener();
      }),
  };
}

/**
 * The source used while none is registered: the browser's network signal (`main.tsx`). Today
 * nothing else exists; the realtime client's state replaces it through
 * {@link registerConnectionSource}.
 */
export function setFallbackConnectionSource(source: ConnectionSource): void {
  fallback = source;
  if (registered === null) {
    reattach();
    notify();
  }
}

/**
 * Hands the indicator over to `source` (the data layer, from the realtime client's state). From
 * then on the network signal no longer drives it: the source answers for "no network" too. The
 * returned function hands it back to the network signal (sign-out, engine stopped). A later
 * registration replaces an earlier one.
 */
export function registerConnectionSource(source: ConnectionSource): () => void {
  registered = source;
  reattach();
  notify();
  return () => {
    if (registered !== source) return;
    registered = null;
    reattach();
    notify();
  };
}
