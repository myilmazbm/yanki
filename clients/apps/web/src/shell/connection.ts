import { useSyncExternalStore } from 'react';
import type { NetworkMonitor } from '@yanki/core';

/**
 * What the connection indicator shows. Until the chat client runs (m3-web-data), the browser's
 * network signal drives it; then the realtime client's state does, through
 * {@link setConnectionState} (`open` → online, `connecting`/`authenticating`/`reconnecting` →
 * connecting, no network → offline).
 */
export type ConnectionState = 'online' | 'connecting' | 'offline';

let state: ConnectionState = 'online';
const listeners = new Set<() => void>();

export function setConnectionState(next: ConnectionState): void {
  if (next === state) return;
  state = next;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function useConnectionState(): ConnectionState {
  return useSyncExternalStore(subscribe, () => state);
}

/** Drive the indicator from the network signal alone. @returns a function that stops it. */
export function trackNetwork(network: NetworkMonitor): () => void {
  setConnectionState(network.online ? 'online' : 'offline');
  return network.subscribe((online) => {
    setConnectionState(online ? 'online' : 'offline');
  });
}
