import { randomUUID } from 'node:crypto';
import { platform } from 'node:os';
import { createChatClient, defaultWebSocketFactory, MemoryStorage } from '@yanki/core';
import type {
  ActivityQuery,
  ChatClient,
  HttpFetch,
  Logger,
  MessageQuery,
  OutboxEntry,
  Storage,
  StoredActivity,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  WebSocketFactory,
  WebSocketLike,
  WriteBatch,
} from '@yanki/core';
import type { Cluster } from './cluster.js';

/** A connection's `Welcome`: when, and on which node (index in the cluster's list). */
export interface WelcomeMark {
  at: number;
  node: number;
}

/**
 * An open connection on the wall clock (UTC ms, comparable with the chaos driver's kill times on
 * the same host): its node, when it was welcomed, and when it left `open` (undefined: still open).
 */
export interface ConnectionSpan {
  node: number;
  openUtcMs: number;
  closeUtcMs: number | undefined;
}

export interface ProbeUserOptions {
  role: string;
  token: string;
  userId: string;
  cluster: Cluster;
  /** Index of the endpoint the first connection goes to. */
  firstNode: number;
  /** Lose one received message in the store, once armed (`--fault drop-peer-message`). */
  dropPeerMessage: boolean;
}

/**
 * A store that silently loses one message written for another sender once armed: a deliberately
 * broken client for the probe's own failing run. Everything else goes to the reference store.
 */
class LossyStorage implements Storage {
  armed = false;
  dropped = 0;
  /** When set, only a message of this conversation is lost (a passenger's DM). */
  conversation: string | undefined;

  constructor(
    private readonly inner: Storage,
    private readonly selfId: string,
  ) {}

  get kv(): Storage['kv'] {
    return this.inner.kv;
  }

  open(): Promise<void> {
    return this.inner.open();
  }

  close(): Promise<void> {
    return this.inner.close();
  }

  clear(): Promise<void> {
    return this.inner.clear();
  }

  write(batch: WriteBatch): Promise<void> {
    const messages = batch.putMessages;
    if (!this.armed || this.dropped > 0 || messages === undefined) return this.inner.write(batch);
    const index = messages.findIndex(
      (m) =>
        m.senderId !== this.selfId &&
        m.body !== '' &&
        (this.conversation === undefined || m.conversationId === this.conversation),
    );
    if (index < 0) return this.inner.write(batch);
    this.dropped++;
    return this.inner.write({ ...batch, putMessages: messages.filter((_, i) => i !== index) });
  }

  getConversation(id: string): Promise<StoredConversation | undefined> {
    return this.inner.getConversation(id);
  }

  listConversations(): Promise<StoredConversation[]> {
    return this.inner.listConversations();
  }

  getMessages(ids: readonly string[]): Promise<(StoredMessage | undefined)[]> {
    return this.inner.getMessages(ids);
  }

  listMessages(conversationId: string, query: MessageQuery): Promise<StoredMessage[]> {
    return this.inner.listMessages(conversationId, query);
  }

  listOutbox(): Promise<OutboxEntry[]> {
    return this.inner.listOutbox();
  }

  destroy(): Promise<void> {
    return this.inner.destroy();
  }

  listThread(
    conversationId: string,
    rootId: string,
    query: MessageQuery,
  ): Promise<StoredMessage[]> {
    return this.inner.listThread(conversationId, rootId, query);
  }

  getMessageLocals(ids: readonly string[]): Promise<(StoredMessageLocal | undefined)[]> {
    return this.inner.getMessageLocals(ids);
  }

  listOperations(): Promise<StoredOperation[]> {
    return this.inner.listOperations();
  }

  listActivity(query: ActivityQuery): Promise<StoredActivity[]> {
    return this.inner.listActivity(query);
  }
}

/**
 * The global WebSocket, with every received text frame shown to `onText` first: the client keeps
 * a request's error to itself, and the probe counts the server's `RATE_LIMITED` answers.
 */
function observingFactory(onText: (text: string) => void): WebSocketFactory {
  return (url, protocols) => {
    const socket = defaultWebSocketFactory(url, protocols);
    let handler: WebSocketLike['onmessage'] = null;
    return {
      get readyState() {
        return socket.readyState;
      },
      send: (data) => {
        socket.send(data);
      },
      close: (code, reason) => {
        socket.close(code, reason);
      },
      get onopen() {
        return socket.onopen;
      },
      set onopen(next) {
        socket.onopen = next;
      },
      get onclose() {
        return socket.onclose;
      },
      set onclose(next) {
        socket.onclose = next;
      },
      get onerror() {
        return socket.onerror;
      },
      set onerror(next) {
        socket.onerror = next;
      },
      get onmessage() {
        return handler;
      },
      set onmessage(next) {
        handler = next;
        socket.onmessage =
          next === null
            ? null
            : (event) => {
                if (typeof event.data === 'string') onText(event.data);
                next(event);
              };
      },
    };
  };
}

/** Core warnings and errors go to stderr, message only: their fields may hold addresses. */
function stderrLogger(role: string): Logger {
  const line = (level: string, message: string): void => {
    process.stderr.write(`  [${role} core ${level}] ${message}\n`);
  };
  return {
    debug() {
      /* dropped */
    },
    info() {
      /* dropped */
    },
    warn: (message) => {
      line('warn', message);
    },
    error: (message) => {
      line('error', message);
    },
  };
}

/**
 * One probe user: the real chat client (`createChatClient`, through its public options only) on
 * an in-memory store, with the seams set the way a host sets them. Two seams carry probe policy:
 *
 * - `random`: its first value picks the first endpoint (the client picks it uniformly at random),
 *   so each user starts on a known node; every later value is `Math.random`.
 * - `fetch`: every HTTP call goes to the node of the connection's current endpoint, as a load
 *   balancer in front of the nodes would route it; a local cluster has none.
 */
export class ProbeUser {
  readonly client: ChatClient;
  readonly resolved = new Map<string, number>();
  readonly welcomes: WelcomeMark[] = [];
  readonly replayCompletes: number[] = [];
  readonly connections: ConnectionSpan[] = [];
  reconnects = 0;
  rateLimited = 0;
  engineErrors = 0;
  private readonly lossy: LossyStorage | undefined;

  constructor(readonly options: ProbeUserOptions) {
    const { cluster } = options;
    const endpoints = cluster.nodes.map((node) => node.wsUrl);
    const httpOf = new Map(cluster.nodes.map((node) => [node.wsUrl, node.httpUrl]));
    const firstHttp = cluster.nodes[options.firstNode]?.httpUrl ?? '';
    const holder: { client?: ChatClient } = {};

    const routed: HttpFetch = (url, init) => {
      const endpoint = holder.client?.ws.endpoint ?? null;
      const base = new URL((endpoint === null ? undefined : httpOf.get(endpoint)) ?? firstHttp);
      const target = new URL(url);
      target.protocol = base.protocol;
      target.host = base.host;
      return fetch(target, init);
    };

    let first = true;
    const random = (): number => {
      if (!first) return Math.random();
      first = false;
      return (options.firstNode + 0.5) / endpoints.length;
    };

    const reference = new MemoryStorage();
    this.lossy = options.dropPeerMessage ? new LossyStorage(reference, options.userId) : undefined;
    const client = createChatClient({
      endpoints,
      baseUrl: firstHttp,
      fetch: routed,
      getToken: () => Promise.resolve(options.token),
      deviceId: randomUUID(),
      userId: options.userId,
      client: {
        platform: 'desktop',
        appVersion: 'chat-probe/0.1.0',
        os: platform(),
        locale: 'en-US',
      },
      storage: this.lossy ?? reference,
      random,
      webSocketFactory: observingFactory((text) => {
        if (text.includes('RATE_LIMITED"')) this.rateLimited++;
      }),
      logger: stderrLogger(options.role),
    });
    holder.client = client;
    this.client = client;

    const nodeIndex = new Map(cluster.nodes.map((node) => [node.nodeId, node.index]));
    client.ws.on('welcome', (welcome) => {
      const node = nodeIndex.get(welcome.nodeId) ?? -1;
      this.welcomes.push({ at: performance.now(), node });
      this.connections.push({ node, openUtcMs: Date.now(), closeUtcMs: undefined });
    });
    client.ws.on('stateChange', (_state, previous) => {
      const last = this.connections.at(-1);
      if (previous === 'open' && last !== undefined && last.closeUtcMs === undefined) {
        last.closeUtcMs = Date.now();
      }
    });
    client.ws.on('frame', (frame) => {
      if (frame.body.case === 'replayComplete') this.replayCompletes.push(performance.now());
    });
    client.ws.on('reconnectScheduled', () => {
      this.reconnects++;
    });
    client.engine.on('outboxResolved', (ids) => {
      for (const id of ids) this.resolved.set(id, (this.resolved.get(id) ?? 0) + 1);
    });
    client.engine.on('error', () => {
      this.engineErrors++;
    });
  }

  get role(): string {
    return this.options.role;
  }

  get userId(): string {
    return this.options.userId;
  }

  /** True when a connection of this user was open on `node` at `utcMs`. */
  wasOn(node: number, utcMs: number): boolean {
    return this.connections.some(
      (c) =>
        c.node === node &&
        c.openUtcMs <= utcMs &&
        (c.closeUtcMs === undefined || c.closeUtcMs >= utcMs),
    );
  }

  /**
   * Arms the store fault, when the probe was asked to break this client; with `conversation`, the
   * lost message is one of that conversation.
   */
  armFault(conversation?: string): void {
    if (this.lossy === undefined) return;
    this.lossy.conversation = conversation;
    this.lossy.armed = true;
  }

  get droppedByFault(): number {
    return this.lossy?.dropped ?? 0;
  }

  /** The node index of the current connection's `Welcome`, or -1 while not open. */
  get node(): number {
    return this.client.ws.state === 'open' ? (this.welcomes.at(-1)?.node ?? -1) : -1;
  }

  /** Every stored message above `afterSeq`, `seq` ascending. */
  async storedAbove(conversationId: string, afterSeq: bigint): Promise<StoredMessage[]> {
    const all: StoredMessage[] = [];
    let cursor = afterSeq;
    for (;;) {
      const page = await this.client.listMessages(conversationId, {
        afterSeq: cursor,
        limit: 1_000,
      });
      all.push(...page);
      const last = page.at(-1);
      if (last === undefined || page.length < 1_000) return all;
      cursor = last.seq;
    }
  }
}
