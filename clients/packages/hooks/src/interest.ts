import type { ChatClient } from '@yanki/core';
import { useEffect } from 'react';
import { useChatClient } from './context.js';
import { normalizeId, sameItems } from './equality.js';

/** `Focus` takes at most this many conversations (docs/protocol.md, `maxFocus`). */
export const MAX_FOCUS = 5;
/** `PresenceSubscribe` takes at most this many users (docs/protocol.md, `maxPresenceSubscriptions`). */
export const MAX_PRESENCE = 200;

const byCodeUnit = (a: string, b: string): number => (a < b ? -1 : a > b ? 1 : 0);

/**
 * The union of what the mounted components asked for, sent as one replacing request. The core's
 * `focus` and `subscribePresence` replace the connection's set and re-send it after every
 * reconnect, so one owner per client must hold the set: two screens calling them directly would
 * undo each other. Changes made in one commit are sent once (a microtask later); the newest
 * registration comes first when the union is cut at the protocol's limit.
 */
class InterestSet {
  private readonly holders = new Map<symbol, readonly string[]>();
  private scheduled = false;
  private sent: readonly string[] = [];

  constructor(
    private readonly apply: (ids: readonly string[]) => Promise<void>,
    private readonly max: number,
  ) {}

  set(token: symbol, ids: readonly string[]): void {
    // Re-inserting moves the holder to the end: the newest interest.
    this.holders.delete(token);
    this.holders.set(token, ids);
    this.schedule();
  }

  delete(token: symbol): void {
    if (this.holders.delete(token)) this.schedule();
  }

  private schedule(): void {
    if (this.scheduled) return;
    this.scheduled = true;
    void Promise.resolve().then(() => {
      this.scheduled = false;
      this.flush();
    });
  }

  private flush(): void {
    const union: string[] = [];
    const seen = new Set<string>();
    for (const ids of [...this.holders.values()].reverse()) {
      for (const id of ids) {
        if (union.length >= this.max) break;
        if (seen.has(id)) continue;
        seen.add(id);
        union.push(id);
      }
    }
    const key = [...union].sort(byCodeUnit);
    if (sameItems(key, this.sent)) return;
    this.sent = key;
    // The core keeps the set and sends it again after a reconnect; a failure now (not
    // connected, a rate limit) changes nothing the screens could act on.
    this.apply(union).catch(() => undefined);
  }
}

interface Interests {
  readonly focus: InterestSet;
  readonly presence: InterestSet;
}

const perClient = new WeakMap<ChatClient, Interests>();

function interestsOf(client: ChatClient): Interests {
  let interests = perClient.get(client);
  if (interests === undefined) {
    interests = {
      focus: new InterestSet((ids) => client.focus(ids), MAX_FOCUS),
      presence: new InterestSet((ids) => client.subscribePresence(ids), MAX_PRESENCE),
    };
    perClient.set(client, interests);
  }
  return interests;
}

function useInterest(kind: keyof Interests, ids: readonly string[]): void {
  const client = useChatClient();
  // A stable key: the effect runs again only when the set of ids changes, not the array.
  const key = ids.map(normalizeId).join(',');
  useEffect(() => {
    const token = Symbol(kind);
    const set = interestsOf(client)[kind];
    set.set(token, key === '' ? [] : key.split(','));
    return () => {
      set.delete(token);
    };
  }, [client, kind, key]);
}

/**
 * The conversation is on screen: typing indicators arrive for it and `ChatClient.typing` is sent
 * for it (the core sends typing only after the focus is acknowledged). At most {@link MAX_FOCUS}
 * conversations, the newest first.
 */
export function useConversationFocus(conversationId: string | undefined): void {
  useInterest('focus', conversationId === undefined ? [] : [conversationId]);
}

/**
 * These users' presence is wanted while the component is mounted (`usePresence` reads it). The
 * union of every mounted component is one subscription of at most {@link MAX_PRESENCE} users,
 * the newest registrations first.
 */
export function usePresenceInterest(userIds: readonly string[]): void {
  useInterest('presence', userIds);
}
