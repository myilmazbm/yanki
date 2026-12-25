// The page's half of web push (docs/m5-plan.md T15 b, d, e; P21; docs/protocol.md "Cihazlar ve web
// push"): registering the service worker, subscribing, telling the server, and leaving. A lazy
// module: loaded with the message notifications in the page's first idle period
// (`notifications.tsx`) and with the settings screen, never in the first load.
//
// It subscribes only while all hold: the last `Welcome` was level 5 and announced the server's web
// push key; the person turned notifications on in the settings and the browser granted the
// permission (asked only by the settings switch, never here); the browser has a service worker and
// a push manager; the page does not run in the desktop shell (the shell rings by itself and no
// worker is registered there). When no key is announced it does nothing at all (P21): no
// registration, no subscription, no removal.
import { inDesktopShell, reportedPlatform } from '../../../platform/webPlatform.ts';
import type { NotifyContent, NotifyPermission } from '../notifyPrefs.ts';
import { clearWorkerPrefs, writeWorkerPrefs } from '../../../sw/prefs.ts';
import type { WorkerPrefs } from '../../../sw/prefs.ts';
import { WORKER_SCOPE, WORKER_URL } from '../../../sw/shared.ts';

/** What the settings line says (`PushLine.tsx`). */
export type PushStatus =
  /** Nothing is known yet (no `Welcome`, or the module is waiting for its first run). */
  | 'unknown'
  /** The desktop application: it notifies by itself. */
  | 'desktop'
  /** This browser has no service worker or push manager. */
  | 'unsupported'
  /** The server does not offer web push (no key announced, or it answered `push_disabled`). */
  | 'not-offered'
  /** The browser's notification permission is missing (not asked yet, or refused). */
  | 'permission'
  /** The person turned notifications off in the settings. */
  | 'off'
  /** Being set up. */
  | 'pending'
  /** Subscribed and known to the server. */
  | 'on'
  /** The organisation's allow-list does not include this browser's push service (`422`). */
  | 'refused'
  /** The last attempt failed (network, server busy); it is tried again. */
  | 'failed';

/** The person's side, from the page (the settings' choice, the browser, the language). */
export interface PersonInputs {
  readonly userId: string | null;
  readonly enabled: boolean;
  readonly permission: NotifyPermission;
  readonly content: NotifyContent;
  readonly locale: 'tr' | 'en';
}

/** The server's side, from the last `Welcome` of the connection. */
export interface ServerInputs {
  /** The effective feature level (`ChatState.featureLevel`). */
  readonly level: number;
  /** `Welcome.limits.webPushPublicKey`, `undefined` or empty when not announced. */
  readonly key: string | undefined;
  readonly ringSeconds: number;
  /** The `Welcome` itself: a new one is a new connection. */
  readonly welcome: object;
}

export interface SubscriptionLike {
  readonly endpoint: string;
  readonly options?: { readonly applicationServerKey?: ArrayBuffer | null };
  toJSON(): { readonly keys?: Readonly<Record<string, string | undefined>> };
  unsubscribe(): Promise<boolean>;
}

export interface RegistrationLike {
  readonly pushManager: {
    getSubscription(): Promise<SubscriptionLike | null>;
    subscribe(options: {
      userVisibleOnly: boolean;
      applicationServerKey: Uint8Array<ArrayBuffer>;
    }): Promise<SubscriptionLike>;
  };
  getNotifications(
    filter?: GetNotificationOptions,
  ): Promise<readonly { readonly data?: unknown; close(): void }[]>;
  showNotification(title: string, options?: NotificationOptions): Promise<void>;
  unregister(): Promise<boolean>;
}

export interface ContainerLike {
  register(url: string, options: RegistrationOptions): Promise<RegistrationLike>;
  getRegistration(scope: string): Promise<RegistrationLike | undefined>;
  readonly ready: Promise<RegistrationLike>;
}

export interface WebPushDeps {
  /** The page runs in the desktop shell (also before its bridge answered). */
  readonly inShell: () => boolean;
  /** `navigator.serviceWorker` when the browser also has a push manager; `undefined` otherwise. */
  readonly container: () => ContainerLike | undefined;
  /** A request to our own origin with the session cookie; rejects on a network error. */
  readonly request: (
    method: 'PUT' | 'DELETE',
    path: string,
    body?: unknown,
  ) => Promise<{ readonly status: number; readonly code?: string }>;
  readonly device: () => {
    readonly id: string;
    readonly platform: string;
    readonly name: string;
    readonly appVersion: string;
  };
  /** The page's plain storage: who the browser's subscription was made for. */
  readonly storage: {
    get(key: string): string | null;
    set(key: string, value: string): void;
    remove(key: string): void;
  };
  readonly prefs: {
    write(prefs: WorkerPrefs): Promise<void>;
    clear(): Promise<void>;
  };
  /** Runs `run` after `ms`; returns the cancel. */
  readonly setTimer: (run: () => void, ms: number) => () => void;
}

/** The level that carries devices and web push (`FEATURE_LEVEL_M5` of the core). */
const PUSH_FEATURE_LEVEL = 5;
/** Who the browser's subscription was made for (a user id, as the settings' own keys hold it). */
export const OWNER_KEY = 'yanki.push.owner';
/**
 * The announced key the browser's subscription was made with: compared when the browser does not
 * report `options.applicationServerKey` (docs/protocol.md "Ömür": a different key, a new one).
 */
export const SUBSCRIBED_KEY = 'yanki.push.key';
/**
 * The announced key under which the server answered `422 push_endpoint_refused` (permanent in the
 * protocol's table): no subscription is made again while the same key is announced. Removed at
 * sign-out, at the session's end and when the person turns notifications off.
 */
export const REFUSED_KEY = 'yanki.push.refused';
/** How long each step of leaving (the server's `DELETE`, the unsubscribe, ...) is waited for. */
const SIGN_OUT_WAIT_MS = 3_000;
/** How long a running attempt is waited for at sign-out before it is left to drop what it makes. */
const SETTLE_WAIT_MS = 3_000;
/** How long the worker's registration and activation are waited for. */
const READY_WAIT_MS = 10_000;
/** How long the browser vendor's push service is waited for (subscribe, unsubscribe). */
const PUSH_SERVICE_WAIT_MS = 20_000;
/** How long one request to our own server is waited for. */
const REQUEST_WAIT_MS = 15_000;
const RETRY_FIRST_MS = 30_000;
const RETRY_MAX_MS = 600_000;

/** A run that a sign-out or the session's end overtook: it stops and keeps nothing it made. */
class Overtaken extends Error {
  constructor() {
    super('overtaken by leaving');
  }
}

function decodeKey(key: string): Uint8Array<ArrayBuffer> | null {
  try {
    const base64 = key.replace(/-/g, '+').replace(/_/g, '/');
    const binary = atob(base64 + '='.repeat((4 - (base64.length % 4)) % 4));
    const bytes = new Uint8Array(binary.length);
    for (let index = 0; index < binary.length; index++) bytes[index] = binary.charCodeAt(index);
    // An uncompressed P-256 point (docs/protocol.md "Duyuru": 65 bytes).
    return bytes.length === 65 && bytes.at(0) === 4 ? bytes : null;
  } catch {
    return null;
  }
}

/**
 * Whether `subscription` was made with the announced key. A browser that does not report the key
 * it subscribed with is judged by the key recorded at subscription time (`recorded`); with no
 * record the subscription is taken as made with another key and made anew.
 */
function sameKey(
  subscription: SubscriptionLike,
  key: Uint8Array,
  announced: string,
  recorded: string | null,
): boolean {
  const current = subscription.options?.applicationServerKey;
  if (current === undefined || current === null) return recorded === announced;
  const bytes = new Uint8Array(current);
  return bytes.length === key.length && bytes.every((byte, index) => byte === key[index]);
}

function timeout<T>(promise: Promise<T>, ms: number, setTimer: WebPushDeps['setTimer']) {
  return new Promise<T>((resolve, reject) => {
    const cancel = setTimer(() => {
      reject(new Error('timed out'));
    }, ms);
    promise.then(
      (value) => {
        cancel();
        resolve(value);
      },
      (error: unknown) => {
        cancel();
        reject(error instanceof Error ? error : new Error('failed'));
      },
    );
  });
}

export class WebPush {
  private person: PersonInputs | null = null;
  private server: ServerInputs | null = null;
  private current: PushStatus = 'unknown';
  private readonly listeners = new Set<() => void>();
  private running: Promise<void> | null = null;
  private again = false;
  /**
   * Raised by every sign-out and every end of a session: a run started under an older value was
   * overtaken by leaving and keeps nothing it makes (it neither stores, nor writes, nor tells).
   */
  private generation = 0;
  /** The `Welcome` whose connection's server answered `push_disabled`: not asked again on it. */
  private disabledOn: object | null = null;
  /** The endpoint and key the server was told of in this page (once each). */
  private told: string | null = null;
  private failures = 0;
  private cancelRetry: (() => void) | null = null;
  private registration: RegistrationLike | null = null;

  constructor(private readonly deps: WebPushDeps) {}

  status(): PushStatus {
    return this.deps.inShell() ? 'desktop' : this.current;
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  }

  /**
   * The registration notifications of this page may be shown through while push is on: a push's
   * notification and the page's own then share one kind of notification, so the same tag replaces
   * instead of standing beside it (Chromium keys a page's and a worker's notifications apart).
   */
  activeRegistration(): RegistrationLike | null {
    return this.current === 'on' ? this.registration : null;
  }

  setPerson(person: PersonInputs): void {
    const previous = this.person;
    this.person = person;
    if (
      previous !== null &&
      previous.userId === person.userId &&
      previous.enabled === person.enabled &&
      previous.permission === person.permission &&
      previous.content === person.content &&
      previous.locale === person.locale
    )
      return;
    this.schedule();
  }

  setServer(server: ServerInputs): void {
    this.server = server;
    this.schedule();
  }

  /** Settles after every scheduled run (tests, sign-out). */
  async settled(): Promise<void> {
    while (this.running !== null) await this.running;
  }

  /**
   * The sign-out step: the server deletes the session's subscriptions, the browser drops its own,
   * the worker's record and its notifications go. Never fails the sign-out and never waits
   * unbounded: a running attempt is waited for a short while and then left behind (it drops what
   * it makes when it ends); when the request cannot be made, the server's own rule (a
   * subscription dies with its session) still holds and the browser's side goes anyway.
   */
  async signOut(): Promise<void> {
    await this.overtake();
    await this.leave(true);
  }

  /** The session ended without a sign-out here (revoked, expired): the browser's side goes. */
  async sessionEnded(): Promise<void> {
    await this.overtake();
    await this.leave(false);
  }

  /** Marks every running attempt as overtaken, waits for it a bounded while, then detaches it. */
  private async overtake(): Promise<void> {
    this.generation += 1;
    this.cancelRetry?.();
    this.cancelRetry = null;
    await timeout(this.settled(), SETTLE_WAIT_MS, this.deps.setTimer).catch(() => undefined);
    // A run still waiting (on the push service, on our server) ends on its own; the next sign-in
    // of this page starts afresh instead of queueing behind it.
    this.running = null;
    this.again = false;
  }

  private set(status: PushStatus): void {
    if (this.current === status) return;
    this.current = status;
    for (const listener of [...this.listeners]) listener();
  }

  private schedule(): void {
    if (this.running !== null) {
      this.again = true;
      return;
    }
    const generation = this.generation;
    // Assigned before the loop's first await returns: its `finally` always sees it.
    let loop: Promise<void> | null = null;
    loop = (async () => {
      try {
        do {
          this.again = false;
          try {
            await this.run(generation);
          } catch {
            if (generation === this.generation) this.fail();
          }
        } while (generation === this.generation && this.rerun());
      } finally {
        if (this.running === loop) this.running = null;
      }
    })();
    this.running = loop;
  }

  /** Whether a change came in while the last run ran (read through a call: the loop's flag). */
  private rerun(): boolean {
    return this.again;
  }

  /** Throws when a sign-out or the session's end overtook the run of `generation`. */
  private check(generation: number): void {
    if (generation !== this.generation) throw new Overtaken();
  }

  private bounded<T>(promise: Promise<T>, ms: number): Promise<T> {
    return timeout(promise, ms, this.deps.setTimer);
  }

  private fail(): void {
    this.set('failed');
    this.failures += 1;
    this.cancelRetry?.();
    const delay = Math.min(RETRY_FIRST_MS * 2 ** (this.failures - 1), RETRY_MAX_MS);
    this.cancelRetry = this.deps.setTimer(() => {
      this.cancelRetry = null;
      this.schedule();
    }, delay);
  }

  private async run(generation: number): Promise<void> {
    if (this.deps.inShell()) {
      this.set('desktop');
      return;
    }
    const container = this.deps.container();
    if (container === undefined) {
      this.set('unsupported');
      return;
    }
    const server = this.server;
    const person = this.person;
    if (server === null || person?.userId == null) return;
    const key = server.level >= PUSH_FEATURE_LEVEL ? server.key : undefined;
    // P21: no key announced (or a server that said "disabled" on this connection): nothing is
    // registered, subscribed or removed; a subscription the browser already has stays as it is.
    if (key === undefined || key === '' || this.disabledOn === server.welcome) {
      this.set('not-offered');
      return;
    }
    const keyBytes = decodeKey(key);
    if (keyBytes === null) {
      this.set('not-offered');
      return;
    }
    const refusedUnder = this.deps.storage.get(REFUSED_KEY);
    if (refusedUnder === key) {
      this.set('refused');
      return;
    }
    // A refusal under a key the server no longer announces: its settings changed, asked once more.
    if (refusedUnder !== null) this.deps.storage.remove(REFUSED_KEY);
    if (!person.enabled || person.permission !== 'granted') {
      this.set(
        person.permission === 'denied' || (person.enabled && person.permission !== 'granted')
          ? 'permission'
          : 'off',
      );
      // Turned off (or the permission withdrawn): what this browser holds goes, the server's too.
      await this.leave(true, false);
      return;
    }
    if (this.current !== 'on') this.set('pending');
    await this.bounded(
      container.register(WORKER_URL, { scope: WORKER_SCOPE, updateViaCache: 'none' }),
      READY_WAIT_MS,
    );
    const registration = await this.bounded(container.ready, READY_WAIT_MS);
    this.check(generation);
    let subscription = await registration.pushManager.getSubscription();
    this.check(generation);
    // Never inherited: a subscription made for someone else on this browser profile, or with a
    // key the server no longer has, is dropped and made anew.
    if (
      subscription !== null &&
      (this.deps.storage.get(OWNER_KEY) !== person.userId ||
        !sameKey(subscription, keyBytes, key, this.deps.storage.get(SUBSCRIBED_KEY)))
    ) {
      await this.bounded(subscription.unsubscribe(), PUSH_SERVICE_WAIT_MS).catch(() => false);
      this.check(generation);
      subscription = null;
      this.told = null;
    }
    if (subscription === null) {
      const made = await this.bounded(
        registration.pushManager.subscribe({
          userVisibleOnly: true,
          applicationServerKey: keyBytes,
        }),
        PUSH_SERVICE_WAIT_MS,
      );
      if (generation !== this.generation) {
        // Made after the person left: dropped, never kept or told.
        await this.bounded(made.unsubscribe(), SIGN_OUT_WAIT_MS).catch(() => false);
        throw new Overtaken();
      }
      subscription = made;
    }
    this.deps.storage.set(OWNER_KEY, person.userId);
    this.deps.storage.set(SUBSCRIBED_KEY, key);
    await this.deps.prefs.write({
      content: person.content,
      locale: person.locale,
      ringSeconds: server.ringSeconds,
    });
    this.check(generation);
    const told = `${subscription.endpoint}\n${key}`;
    if (this.told !== told) {
      const outcome = await this.tell(subscription, generation);
      if (outcome === 'disabled') {
        this.disabledOn = server.welcome;
        await this.leave(false, false);
        this.set('not-offered');
        return;
      }
      if (outcome === 'refused') {
        await this.leave(false, false);
        // Kept across page loads (permanent in the protocol's table) under the announced key.
        this.deps.storage.set(REFUSED_KEY, key);
        this.set('refused');
        return;
      }
      if (outcome === 'failed') throw new Error('the server did not take the subscription');
      this.told = told;
    }
    this.failures = 0;
    this.registration = registration;
    this.set('on');
  }

  /**
   * `PUT /api/v1/push/web`, the device first (docs/protocol.md: `409 device_required` otherwise).
   * The protocol has the client register its device at every level-5 session; this module does it
   * only before a subscription. Who registers web devices at the `Welcome` is open for the lead.
   */
  private async tell(
    subscription: SubscriptionLike,
    generation: number,
  ): Promise<'ok' | 'disabled' | 'refused' | 'failed'> {
    const keys = subscription.toJSON().keys ?? {};
    const body = { endpoint: subscription.endpoint, p256dh: keys.p256dh, auth: keys.auth };
    for (let attempt = 0; attempt < 2; attempt++) {
      const device = this.deps.device();
      const registered = await this.bounded(
        this.deps.request('PUT', `/api/v1/devices/${device.id}`, {
          platform: device.platform,
          name: device.name,
          appVersion: device.appVersion,
        }),
        REQUEST_WAIT_MS,
      );
      this.check(generation);
      if (registered.status !== 200 && registered.status !== 201) return 'failed';
      const answer = await this.bounded(
        this.deps.request('PUT', '/api/v1/push/web', body),
        REQUEST_WAIT_MS,
      );
      this.check(generation);
      if (answer.status === 200 || answer.status === 201) return 'ok';
      if (answer.status === 409 && answer.code === 'push_disabled') return 'disabled';
      if (answer.status === 422 && answer.code === 'push_endpoint_refused') return 'refused';
      if (answer.status === 409 && answer.code === 'device_required') continue;
      return 'failed';
    }
    return 'failed';
  }

  /**
   * Drops what this browser holds for push: the server's subscriptions of the session (`server`,
   * when the server speaks level 5 and the browser has something to drop), the browser's
   * subscription, the worker's record, its notifications (`all`) and its registration, and the
   * notes of whom and with which key it was made and of a refusal. Every step that leaves the
   * page is bounded; the notes go first, so that nothing a later step waits on can keep them.
   */
  private async leave(server: boolean, all = true): Promise<void> {
    this.cancelRetry?.();
    this.cancelRetry = null;
    this.registration = null;
    this.told = null;
    const owned = this.deps.storage.get(OWNER_KEY) !== null;
    this.deps.storage.remove(OWNER_KEY);
    this.deps.storage.remove(SUBSCRIBED_KEY);
    this.deps.storage.remove(REFUSED_KEY);
    const container = this.deps.inShell() ? undefined : this.deps.container();
    let registration: RegistrationLike | undefined;
    try {
      registration =
        container === undefined
          ? undefined
          : await this.bounded(container.getRegistration(WORKER_SCOPE), SIGN_OUT_WAIT_MS);
    } catch {
      registration = undefined;
    }
    if (registration === undefined && !owned) return;
    const subscription =
      registration === undefined
        ? null
        : await this.bounded(registration.pushManager.getSubscription(), SIGN_OUT_WAIT_MS).catch(
            () => null,
          );
    const level = this.server?.level ?? 0;
    if (server && level >= PUSH_FEATURE_LEVEL && (subscription !== null || owned)) {
      await this.bounded(this.deps.request('DELETE', '/api/v1/push/web'), SIGN_OUT_WAIT_MS).catch(
        () => undefined,
      );
    }
    if (subscription !== null)
      await this.bounded(subscription.unsubscribe(), SIGN_OUT_WAIT_MS).catch(() => false);
    if (all && registration !== undefined) {
      const shown = await this.bounded(registration.getNotifications(), SIGN_OUT_WAIT_MS).catch(
        () => [],
      );
      for (const notification of shown) notification.close();
    }
    if (registration !== undefined)
      await this.bounded(registration.unregister(), SIGN_OUT_WAIT_MS).catch(() => false);
    await this.bounded(this.deps.prefs.clear(), SIGN_OUT_WAIT_MS).catch(() => undefined);
  }
}

// ---- The page's instance ---------------------------------------------------------------------

function browserLabel(): string {
  const agent = navigator.userAgent;
  const browser = agent.includes('Edg/')
    ? 'Edge'
    : agent.includes('Firefox/')
      ? 'Firefox'
      : agent.includes('Chrome/')
        ? 'Chrome'
        : agent.includes('Safari/')
          ? 'Safari'
          : 'Browser';
  const system = agent.includes('Windows')
    ? 'Windows'
    : agent.includes('Android')
      ? 'Android'
      : /iPhone|iPad|iPod/.test(agent)
        ? 'iOS'
        : agent.includes('Macintosh')
          ? 'macOS'
          : agent.includes('Linux')
            ? 'Linux'
            : '';
  return system === '' ? browser : `${browser}, ${system}`;
}

/** The page's deps: the browser's own objects. */
export function browserDeps(deviceId: () => string): WebPushDeps {
  return {
    inShell: inDesktopShell,
    container: () =>
      'serviceWorker' in navigator && 'PushManager' in window ? navigator.serviceWorker : undefined,
    request: async (method, path, body) => {
      const response = await window.fetch(window.location.origin + path, {
        method,
        headers: {
          Accept: 'application/json',
          ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
        },
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
        credentials: 'same-origin',
        cache: 'no-store',
      });
      let code: string | undefined;
      if (response.status >= 400) {
        try {
          const problem = (await response.json()) as { code?: unknown };
          if (typeof problem.code === 'string') code = problem.code;
        } catch {
          code = undefined;
        }
      }
      return code === undefined ? { status: response.status } : { status: response.status, code };
    },
    device: () => ({
      id: deviceId(),
      platform: reportedPlatform(),
      name: browserLabel(),
      appVersion: __YANKI_WEB_VERSION__,
    }),
    storage: {
      get: (key) => {
        try {
          return window.localStorage.getItem(key);
        } catch {
          return null;
        }
      },
      set: (key, value) => {
        try {
          window.localStorage.setItem(key, value);
        } catch {
          // Not kept: the next page cannot tell whom the subscription was for and makes it anew.
        }
      },
      remove: (key) => {
        try {
          window.localStorage.removeItem(key);
        } catch {
          // Storage disabled: nothing was kept either.
        }
      },
    },
    prefs: {
      write: (prefs) => writeWorkerPrefs(indexedDB, prefs),
      clear: () => clearWorkerPrefs(indexedDB),
    },
    setTimer: (run, ms) => {
      const handle = setTimeout(run, ms);
      return () => {
        clearTimeout(handle);
      };
    },
  };
}
