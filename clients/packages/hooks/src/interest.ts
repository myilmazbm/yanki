import type { ChatClient } from '@yanki/core';
import { systemTimerHost } from '@yanki/core';
import { useEffect } from 'react';
import { useChatClient } from './context.js';
import { normalizeId, sameItems } from './equality.js';

/** `Focus` takes at most this many conversations (docs/protocol.md, `maxFocus`). */
export const MAX_FOCUS = 5;
/** `PresenceSubscribe` takes at most this many users (docs/protocol.md, `maxPresenceSubscriptions`). */
export const MAX_PRESENCE = 200;

/**
 * Presence subscriptions go at most once per this window (P20 fj): the first change goes at once,
 * later ones within the window are gathered and sent at its end. The server's `PresenceSubscribe`
 * bucket refills one a second (burst five), so a list that reorders, remounts or learns its peers
 * row by row stays inside it; a refusal is still sent again by the core after `retryAfterMs`.
 */
const PRESENCE_WINDOW_MS = 1_000;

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
 *
 * With `windowMs`, a request goes at most once per window: a change inside the window waits for
 * its end (at most `windowMs`) and goes together with every other change made meanwhile.
 */
class InterestSet {
  private readonly holders = new Map<symbol, readonly string[]>();
  private scheduled = false;
  /** What the server holds as far as this set knows; `null` after a refused or failed request. */
  private sent: readonly string[] | null = [];
  /** The last request made, answered or not (a store change does not repeat it). */
  private attempted: readonly string[] = [];
  private unwatch: (() => void) | null = null;
  /** When the last request went (`windowMs` only). */
  private lastSentAt = Number.NEGATIVE_INFINITY;
  /** A change waits for the end of the current window (its timer is armed). */
  private windowArmed = false;

  constructor(
    private readonly apply: (ids: readonly string[]) => Promise<void>,
    private readonly max: number,
    private readonly options: {
      known?: (id: string) => boolean;
      watch?: (listener: () => void) => () => void;
      windowMs?: number;
    } = {},
  ) {}

  set(token: symbol, ids: readonly string[]): void {
    // Re-inserting moves the holder to the end: the newest interest.
    this.holders.delete(token);
    this.holders.set(token, ids);
    this.unwatch ??=
      this.options.watch?.(() => {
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
        if (seen.has(id) || this.options.known?.(id) === false) continue;
        seen.add(id);
        union.push(id);
      }
    }
    const key = [...union].sort(byCodeUnit);
    const unchanged = fromWatch
      ? sameItems(key, this.attempted)
      : this.sent !== null && sameItems(key, this.sent);
    if (unchanged) return;
    const windowMs = this.options.windowMs ?? 0;
    if (windowMs > 0) {
      const timers = systemTimerHost;
      // A wall clock that stepped back must not stretch the window past `windowMs`: the window
      // then counts from now.
      const now = timers.now();
      if (now < this.lastSentAt) this.lastSentAt = now;
      const wait = this.lastSentAt + windowMs - now;
      if (wait > 0) {
        // The window's end sends whatever the union is then (it may be back to what was sent).
        if (!this.windowArmed) {
          this.windowArmed = true;
          timers.setTimeout(() => {
            this.windowArmed = false;
            this.flush(false);
          }, wait);
        }
        return;
      }
      this.lastSentAt = now;
    }
    this.attempted = key;
    this.sent = key;
    // The core keeps the set and sends it again after a reconnect, and after a transient failure
    // (a rate limit, `UNAVAILABLE`, `INTERNAL`, no answer). A refusal or a failure now leaves the
    // server's set unknown: the next change of the holders sends again too.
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
      // Focus is not gathered: typing waits for its Ack, and it changes only on navigation.
      focus: new InterestSet((ids) => client.focus(ids), MAX_FOCUS, {
        known: (id) => client.store.conversation(id) !== undefined,
        watch: (listener) => client.store.subscribe(listener),
      }),
      presence: new InterestSet((ids) => client.subscribePresence(ids), MAX_PRESENCE, {
        windowMs: PRESENCE_WINDOW_MS,
      }),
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
