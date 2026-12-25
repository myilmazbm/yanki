import type {
  FakeChatChaos,
  FakeChatEvent,
  FakeChatServer,
  FakeClock,
  FakeTruth,
} from '@yanki/test-utils';
import { createFakeClock, flush, startFakeChatServer } from '@yanki/test-utils';
import { createChatClient, MemoryStorage } from '../src/index.js';
import type {
  ChatClient,
  HttpFetch,
  OperationFailure,
  OutboxEntry,
  Storage,
  StoredConversation,
  StoredMessage,
  SyncTuning,
  TimerHost,
  WebSocketFactory,
  WriteBatch,
} from '../src/index.js';
import { seededRandom } from './helpers.js';

/**
 * A chat client wired to the fake chat server on a virtual clock. The client process can
 * "crash": every seam of the old instance (timers, sockets, storage, fetch) goes dead at once,
 * and a new instance starts on the same storage, which holds exactly what was committed.
 */
export interface ChatHarness {
  server: FakeChatServer;
  clock: FakeClock;
  /** The store of the current client process. */
  readonly storage: Storage;
  userId: string;
  readonly client: ChatClient;
  /** Start the current client and wait until it is open. */
  start(): Promise<void>;
  settle(rounds?: number): Promise<void>;
  advance(ms: number): Promise<void>;
  /** Kill the client process abruptly and start a new one on the same storage. */
  crash(): Promise<void>;
  /** Faults off, held frames out, then enough virtual time for every recovery path. */
  quiesce(): Promise<void>;
  dispose(): void;
  /**
   * The bodies of `POST /api/v1/client-errors` that reached the server (the fake has no such
   * route; the harness answers it with 204 and keeps the body here).
   */
  readonly clientErrors: {
    kind?: string;
    platform?: string;
    appVersion?: string;
    audit?: Record<string, unknown>;
  }[];
  /** Every `operationFailed` of every client process, in order. */
  readonly operationFailures: OperationFailure[];
  /** How many `/sync` requests the server has answered with rows, over every client process. */
  readonly syncsServed: number;
  /** Per `/sync` answer of the current client process, in order: the conversations it listed. */
  readonly syncAnswers: readonly ReadonlySet<string>[];
}

export interface ChatHarnessOptions {
  seed?: number;
  chaos?: FakeChatChaos;
  tuning?: Partial<SyncTuning>;
  /** Users besides the client's own; created on the server. */
  others?: string[];
  /**
   * The store a client process opens, called once per process (start and every crash). It must
   * return a view of one underlying store, which holds exactly what was committed. Default: one
   * shared `MemoryStorage`.
   */
  openStorage?: () => Storage;
  /** The fake server's `onFault`: every fault decision, synchronously. */
  onFault?: (event: FakeChatEvent) => void;
  /** Every batch a live client process commits, at the moment it hands it to the store. */
  onWrite?: (batch: WriteBatch) => void;
  /**
   * The node's `Yanki:Operations:LossAuditEnabled`, announced in `Welcome` (T12). Default `true`:
   * the harness is a pilot node, where clients audit.
   */
  lossAuditEnabled?: boolean;
}

class DeadProcess extends Error {}

/** Wrap the seams of one client instance so they can all die together. */
function killable(
  clock: FakeClock,
  storage: Storage,
  server: FakeChatServer,
  inflight: { count: number },
  clientErrors: ChatHarness['clientErrors'],
  onSyncServed: (body: Promise<string>) => void,
  onWrite: (batch: WriteBatch) => void,
): {
  timers: TimerHost;
  storage: Storage;
  fetch: HttpFetch;
  webSocketFactory: WebSocketFactory;
  kill: () => void;
} {
  let dead = false;
  const guard = <T>(run: () => Promise<T>): Promise<T> => {
    if (dead) return Promise.reject(new DeadProcess('process is dead'));
    inflight.count += 1;
    return run().finally(() => {
      inflight.count -= 1;
    });
  };
  const never = <T>(): Promise<T> =>
    new Promise<T>(() => {
      /* a dead process never sees the answer */
    });
  return {
    timers: {
      setTimeout: (handler, ms) =>
        clock.setTimeout(() => {
          if (!dead) handler();
        }, ms),
      clearTimeout: (handle) => {
        clock.clearTimeout(handle);
      },
      now: () => clock.now(),
    },
    storage: {
      kv: {
        get: (key) => guard(() => storage.kv.get(key)),
        set: (key, value) => guard(() => storage.kv.set(key, value)),
        delete: (key) => guard(() => storage.kv.delete(key)),
        keys: (prefix) => guard(() => storage.kv.keys(prefix)),
      },
      open: () => guard(() => storage.open()),
      close: () => guard(() => storage.close()),
      clear: () => guard(() => storage.clear()),
      write: (batch) =>
        guard(() => {
          onWrite(batch);
          return storage.write(batch);
        }),
      getConversation: (id) => guard(() => storage.getConversation(id)),
      listConversations: () => guard(() => storage.listConversations()),
      getMessages: (ids) => guard(() => storage.getMessages(ids)),
      listMessages: (id, query) => guard(() => storage.listMessages(id, query)),
      listOutbox: () => guard(() => storage.listOutbox()),
      destroy: () => guard(() => storage.destroy()),
      listThread: (id, rootId, query) => guard(() => storage.listThread(id, rootId, query)),
      getMessageLocals: (ids) => guard(() => storage.getMessageLocals(ids)),
      listOperations: () => guard(() => storage.listOperations()),
      listActivity: (query) => guard(() => storage.listActivity(query)),
    },
    fetch: (url, init) => {
      if (dead) return never();
      if (init.method === 'POST' && new URL(url).pathname === '/api/v1/client-errors') {
        clientErrors.push(JSON.parse(init.body ?? '{}') as ChatHarness['clientErrors'][number]);
        return Promise.resolve({
          status: 204,
          headers: { get: () => null },
          text: () => Promise.resolve(''),
        });
      }
      return server.fetch(url, init).then((r) => {
        // Read aside: the client gets the answer in the same turn as without this.
        if (r.status === 200 && new URL(url).pathname === '/api/v1/sync') onSyncServed(r.text());
        return dead ? never() : r;
      });
    },
    webSocketFactory: (url) => server.webSocketFactory(url),
    kill: () => {
      dead = true;
    },
  };
}

export function createChatHarness(options: ChatHarnessOptions = {}): ChatHarness {
  const random = seededRandom(options.seed ?? 0x5eed);
  const server = startFakeChatServer({
    random,
    chaos: options.chaos ?? {},
    server: { lossAuditEnabled: options.lossAuditEnabled ?? true },
    ...(options.onFault === undefined ? {} : { onFault: options.onFault }),
  });
  const clock = createFakeClock();
  const memory = new MemoryStorage();
  const openStorage = options.openStorage ?? ((): Storage => memory);
  let storage: Storage = memory;
  /** Storage calls not yet settled; an asynchronous store needs event-loop turns to finish. */
  const inflight = { count: 0 };
  const userId = server.addUser('client');
  const clientErrors: ChatHarness['clientErrors'] = [];
  const operationFailures: OperationFailure[] = [];
  let syncsServed = 0;
  let syncAnswers: ReadonlySet<string>[] = [];
  let kill: () => void = () => undefined;
  let client: ChatClient;

  const make = (): ChatClient => {
    storage = openStorage();
    const answers: ReadonlySet<string>[] = [];
    syncAnswers = answers;
    const seams = killable(
      clock,
      storage,
      server,
      inflight,
      clientErrors,
      (body) => {
        syncsServed += 1;
        void body.then((text) => {
          const { conversations } = JSON.parse(text) as { conversations: { id: string }[] };
          answers.push(new Set(conversations.map((row) => row.id)));
        });
      },
      (batch) => options.onWrite?.(batch),
    );
    kill = seams.kill;
    const made = createChatClient({
      endpoints: ['ws://n1.corp.example/ws', 'ws://n2.corp.example/ws'],
      baseUrl: 'https://yanki.corp.example',
      fetch: seams.fetch,
      getToken: () => Promise.resolve(server.token(userId)),
      deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
      userId,
      client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
      storage: seams.storage,
      webSocketFactory: seams.webSocketFactory,
      timers: seams.timers,
      random,
      ...(options.tuning === undefined ? {} : { tuning: options.tuning }),
    });
    made.on('operationFailed', (failure) => operationFailures.push(failure));
    return made;
  };
  client = make();

  // Virtual time must not run ahead of storage I/O: a real store finishes a write long before a
  // second passes, an asynchronous fake one (IndexedDB) needs many event-loop turns for it.
  const drainStorage = async (): Promise<void> => {
    for (let i = 0; inflight.count > 0; i += 1) {
      if (i > 100_000) throw new Error('storage calls never settled');
      await flush();
    }
  };
  const settle = async (rounds = 6): Promise<void> => {
    for (let i = 0; i < rounds; i += 1) {
      await flush();
      await drainStorage();
    }
  };
  /** Advance deadline by deadline, letting storage settle after each. */
  const advance = async (ms: number): Promise<void> => {
    const target = clock.now() + Math.max(0, ms);
    for (let steps = 0; ; steps += 1) {
      if (steps > 100_000) throw new Error('a timer keeps re-arming itself');
      const next = clock.armedDeadlines()[0];
      if (next === undefined || next > target) break;
      await clock.advanceAsync(Math.max(0, next - clock.now()));
      await settle(2);
    }
    await clock.advanceAsync(Math.max(0, target - clock.now()));
    await settle();
  };
  const waitOpen = async (): Promise<void> => {
    for (let spent = 0; client.ws.state !== 'open'; spent += 250) {
      if (spent > 120_000) throw new Error(`client never opened (state ${client.ws.state})`);
      await advance(250);
    }
  };

  return {
    server,
    clock,
    clientErrors,
    operationFailures,
    get syncsServed() {
      return syncsServed;
    },
    get syncAnswers() {
      return syncAnswers;
    },
    get storage() {
      return storage;
    },
    userId,
    get client() {
      return client;
    },
    async start() {
      await client.start();
      await settle();
      await waitOpen();
    },
    settle,
    advance,
    async crash() {
      kill();
      server.dropClients();
      await settle();
      client = make();
      await client.start();
      await settle();
    },
    async quiesce() {
      server.chaos = {};
      server.releaseHeld();
      await settle();
      // Long enough for the periodic reconciliation (≤ 11 min) and every fill it starts.
      for (let i = 0; i < 26; i += 1) await advance(30_000);
      await waitOpen();
      for (
        let i = 0;
        i < 40 && !(client.engine.idle && client.outbox.list().length === 0);
        i += 1
      ) {
        await advance(1_000);
      }
    },
    dispose() {
      client.stop();
      kill();
      clock.clearAll();
    },
  };
}

export interface ClientView {
  conversations: Map<string, StoredConversation>;
  messages: Map<string, StoredMessage[]>;
  outbox: OutboxEntry[];
}

export async function clientView(storage: Storage): Promise<ClientView> {
  const conversations = new Map<string, StoredConversation>();
  const messages = new Map<string, StoredMessage[]>();
  for (const c of await storage.listConversations()) {
    conversations.set(c.id, c);
    messages.set(c.id, await storage.listMessages(c.id, { limit: 1_000_000 }));
  }
  return { conversations, messages, outbox: await storage.listOutbox() };
}

/**
 * The convergence check: the client's committed state agrees with the server's truth.
 * Returns the list of disagreements (empty when converged).
 */
export function divergence(truth: FakeTruth, view: ClientView): string[] {
  const problems: string[] = [];
  const serverIds = new Set(truth.conversations.map((row) => String(row.id)));
  for (const id of view.conversations.keys()) {
    if (!serverIds.has(id)) problems.push(`client holds conversation ${id} the user is not in`);
  }
  for (const row of truth.conversations) {
    const id = String(row.id);
    const c = view.conversations.get(id);
    if (c === undefined) {
      problems.push(`conversation ${id} missing on the client`);
      continue;
    }
    if (!c.synced) problems.push(`${id}: still a stub`);
    const lastSeq = BigInt(String(row.lastSeq));
    const lastRev = BigInt(String(row.lastRev));
    if (c.seqWatermark !== lastSeq) {
      problems.push(`${id}: W ${c.seqWatermark.toString()} != lastSeq ${lastSeq.toString()}`);
    }
    if (c.revWatermark !== lastRev) {
      problems.push(`${id}: Wr ${c.revWatermark.toString()} != lastRev ${lastRev.toString()}`);
    }
    if (c.seqApplied.length > 0 || c.revApplied.length > 0) problems.push(`${id}: holes left`);
    if (c.lastReadSeq !== BigInt(String(row.lastReadSeq))) {
      problems.push(`${id}: lastReadSeq ${c.lastReadSeq.toString()} != ${String(row.lastReadSeq)}`);
    }
    const serverMessages = new Map((truth.messages.get(id) ?? []).map((m) => [m.id, m] as const));
    const held = view.messages.get(id) ?? [];
    const heldIds = new Set(held.map((m) => m.id));
    // Every visible message above the history frontier is held…
    for (const m of serverMessages.values()) {
      if (BigInt(m.seq) > c.historyFrontier && !heldIds.has(m.id)) {
        problems.push(`${id}: seq ${m.seq} (above H ${c.historyFrontier.toString()}) missing`);
      }
    }
    // …and every held message is in its current state.
    for (const m of held) {
      const s = serverMessages.get(m.id);
      if (s === undefined) {
        problems.push(`${id}: holds message seq ${m.seq.toString()} the server does not show`);
        continue;
      }
      const rev = BigInt(s.rev ?? '0');
      if (m.seq !== BigInt(s.seq)) problems.push(`${id}: message ${m.id} seq differs`);
      if (m.rev !== rev)
        problems.push(`${id}: seq ${s.seq} rev ${m.rev.toString()} != ${rev.toString()}`);
      if ((m.deletedAt !== undefined) !== (s.deletedAt !== undefined)) {
        problems.push(`${id}: seq ${s.seq} deleted state differs`);
      }
      if (m.body !== (s.body ?? '')) problems.push(`${id}: seq ${s.seq} body differs`);
    }
  }
  // A failed entry is legitimate (a permanent refusal is kept for the user); a pending one is not.
  const pending = view.outbox.filter((entry) => entry.state === 'pending').length;
  if (pending > 0) problems.push(`${pending.toString()} pending outbox entries left`);
  return problems;
}

/**
 * What the watermarks claim, checked at any instant (not only after quiescence): every visible
 * `seq` in `(H, W]` is held, and every held message whose current server rev is `≤ Wr` is in that
 * state. A watermark that moved past a hole breaks the first; a rev watermark past a missing
 * change breaks the second.
 */
export function watermarkViolations(truth: FakeTruth, view: ClientView): string[] {
  const problems: string[] = [];
  for (const [id, c] of view.conversations) {
    if (!c.synced) continue;
    const server = truth.messages.get(id);
    if (server === undefined) continue; // removed meanwhile; the next /sync drops it
    const held = new Map((view.messages.get(id) ?? []).map((m) => [m.id, m] as const));
    for (const s of server) {
      const seq = BigInt(s.seq);
      const rev = BigInt(s.rev ?? '0');
      const mine = held.get(s.id);
      if (seq > c.historyFrontier && seq <= c.seqWatermark && mine === undefined) {
        problems.push(`${id}: W ${c.seqWatermark.toString()} claims seq ${s.seq}, not held`);
      }
      if (mine !== undefined && rev <= c.revWatermark && mine.rev !== rev) {
        problems.push(
          `${id}: Wr ${c.revWatermark.toString()} claims rev ${rev.toString()} of seq ${s.seq}, held rev ${mine.rev.toString()}`,
        );
      }
    }
  }
  return problems;
}
