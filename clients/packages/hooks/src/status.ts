import type { ChatClient, ConversationView } from '@yanki/core';
import { useEffect, useState, useSyncExternalStore } from 'react';
import { useChatClient } from './context.js';
import { normalizeId } from './equality.js';
import { useConversation } from './store.js';

/**
 * Whether the conversation list of a running client has been synchronised with the server since
 * the client started: a `/sync` finished while the realtime connection was up. Asked for only
 * when a screen needs it (a link to a conversation the device does not know), through
 * `ChatClient.reconcile`, which joins a `/sync` already scheduled and otherwise runs one.
 */
class ListSync {
  private done = false;
  private asked = false;
  private readonly listeners = new Set<() => void>();
  private unwatch: (() => void) | null = null;

  constructor(private readonly client: ChatClient) {}

  readonly synced = (): boolean => this.done;

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  request(): void {
    if (this.done || this.asked) return;
    this.asked = true;
    this.client.reconcile().then(
      () => {
        this.settle();
      },
      () => {
        this.settle();
      },
    );
  }

  /**
   * `reconcile` also resolves when the `/sync` failed. A sync that ran while the connection was
   * down proves nothing: the next time the connection is up, it is asked again.
   *
   * Known limit (open for the lead): a `/sync` that failed while the connection was up (a 503, a
   * timeout) counts as synchronised here, because the core exposes no signal of a successful
   * `/sync`; a link to a conversation the device does not know can then say "not found" until a
   * later `/sync` lists it. The proposed fix is a flag in `ChatState` set by a successful `/sync`.
   */
  private settle(): void {
    if (this.client.store.getState().connection === 'open') {
      this.done = true;
      for (const listener of [...this.listeners]) listener();
      return;
    }
    this.asked = false;
    this.unwatch ??= this.client.store.subscribe(() => {
      if (this.client.store.getState().connection !== 'open') return;
      this.unwatch?.();
      this.unwatch = null;
      this.request();
    });
  }
}

const syncs = new WeakMap<ChatClient, ListSync>();

function listSyncOf(client: ChatClient): ListSync {
  let sync = syncs.get(client);
  if (sync === undefined) {
    sync = new ListSync(client);
    syncs.set(client, sync);
  }
  return sync;
}

/**
 * `true` once the conversation list was synchronised with the server since the client started
 * (see {@link ListSync}). With `needed`, a synchronisation is asked for if none is known yet.
 */
export function useListSynced(needed = true): boolean {
  const client = useChatClient();
  const sync = listSyncOf(client);
  const synced = useSyncExternalStore(sync.subscribe, sync.synced);
  useEffect(() => {
    if (needed) sync.request();
  }, [sync, needed]);
  return synced;
}

/** What a screen knows about one conversation. */
export type ConversationStatus =
  | { readonly kind: 'known'; readonly view: ConversationView }
  /** The list may still be on its way (the first synchronisation of a new start). */
  | { readonly kind: 'pending' }
  /** Not in the list although it is synchronised: unknown, or the user is no longer a member. */
  | { readonly kind: 'unknown' };

/**
 * A conversation's view, and whether its absence means something. One the store knew and then
 * dropped (the user was removed: the protocol drops it from the list) is unknown at once. One it
 * never knew (a link to a conversation this device has not seen) is unknown only once the list
 * has been synchronised with the server; until then it is pending, so a link does not say "not
 * found" while the first synchronisation runs (except after a failed `/sync`, see
 * {@link ListSync}'s known limit).
 */
export function useConversationStatus(conversationId: string): ConversationStatus {
  const id = normalizeId(conversationId);
  const view = useConversation(id);
  const [known, setKnown] = useState<string>();
  const synced = useListSynced(view === undefined && known !== id);
  if (view !== undefined) {
    if (known !== id) setKnown(id);
    return { kind: 'known', view };
  }
  return known === id || synced ? { kind: 'unknown' } : { kind: 'pending' };
}
