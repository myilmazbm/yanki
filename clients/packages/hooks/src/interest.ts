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
 *
 * With `known`, only ids it accepts are sent, and the set is looked at again whenever `watch`
 * reports a change: `Focus` is refused as a whole (`NOT_FOUND`) when one conversation does not
 * exist or the caller is not a member, so one stale id (a deleted conversation, a left group, a
 * bad route) must not stop typing for every focused conversation.
 */
class InterestSet {
  private readonly holders = new Map<symbol, readonly string[]>();
  private scheduled = false;
  /** What the server holds as far as this set knows; `null` after a refused or failed request. */
  private sent: readonly string[] | null = [];
  /** The last request made, answered or not (a store change does not repeat it). */
  private attempted: readonly string[] = [];
  private unwatch: (() => void) | null = null;

  constructor(
    private readonly apply: (ids: readonly string[]) => Promise<void>,
    private readonly max: number,
    private readonly known?: (id: string) => boolean,
    private readonly watch?: (listener: () => void) => () => void,
  ) {}

  set(token: symbol, ids: readonly string[]): void {
    // Re-inserting moves the holder to the end: the newest interest.
    this.holders.delete(token);
    this.holders.set(token, ids);
    this.unwatch ??=
      this.watch?.(() => {
        this.flush(true);
      }) ?? null;
    this.schedule();
  }

  delete(token: symbol): void {
    if (!this.holders.delete(token)) return;
    if (this.holders.size === 0) {
      this.unwatch?.();
      this.unwatch = null;
    }
    this.schedule();
  }

  private schedule(): void {
    if (this.scheduled) return;
    this.scheduled = true;
    void Promise.resolve().then(() => {
      this.scheduled = false;
      this.flush(false);
    });
  }

  /** `fromWatch`: only a change of what `known` accepts sends (a failed request is not repeated). */
  private flush(fromWatch: boolean): void {
    const union: string[] = [];
    const seen = new Set<string>();
    for (const ids of [...this.holders.values()].reverse()) {
      for (const id of ids) {
        if (union.length >= this.max) break;
        if (seen.has(id) || this.known?.(id) === false) continue;
        seen.add(id);
        union.push(id);
      }
    }
    const key = [...union].sort(byCodeUnit);
    const unchanged = fromWatch
      ? sameItems(key, this.attempted)
      : this.sent !== null && sameItems(key, this.sent);
    if (unchanged) return;
    this.attempted = key;
    this.sent = key;
    // The core keeps the set and sends it again after a reconnect. A refusal or a failure now
    // (not connected, a rate limit) leaves the server's set unknown: the next change of the
    // holders sends again.
    this.apply(union).catch(() => {
      if (this.attempted === key) this.sent = null;
    });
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
      focus: new InterestSet(
        (ids) => client.focus(ids),
        MAX_FOCUS,
        (id) => client.store.conversation(id) !== undefined,
        (listener) => client.store.subscribe(listener),
      ),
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
