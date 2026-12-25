import type { ClientFrameJson } from '@yanki/protocol/v1';
import type { FakeClock, MemoryServer, MemorySocket } from '@yanki/test-utils';
import { createFakeClock, flush, startMemoryServer } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import { createChatClient, MemoryStorage, WS_CLOSING, WS_OPEN } from '../src/index.js';
import type { ChatClient } from '../src/index.js';
import { seededRandom } from './helpers.js';

const USER = '0190f0a1-0000-7000-8000-00000000a11c';
const PEER = '0190f0a1-0000-7000-8000-00000000b0b0';
const C1 = '0190f0a1-0000-7000-8000-0000000000c1';
const PONG_TIMEOUT_MS = 10_000;
const HEARTBEAT_MS = 25_000;
/** The close handshake of these sockets takes this long. */
const CLOSE_MS = 1_000;
/** A client that asks this often in one test is in the loop: it gets no more answers. */
const SPINNING = 50;

/**
 * A browser delivers `onclose` in a later task, never in a promise job: `readyState` is CLOSING at
 * once and the close comes from a timer.
 */
function closeLater(socket: MemorySocket, clock: FakeClock, finish: () => void): void {
  if (socket.readyState !== WS_OPEN) return;
  socket.readyState = WS_CLOSING;
  clock.setTimeout(() => {
    socket.readyState = WS_OPEN;
    finish();
  }, CLOSE_MS);
}

interface Setup {
  server: MemoryServer;
  clock: FakeClock;
  client: ChatClient;
  /** The bodies of the sends and edits the server received. */
  received: string[];
  /** Sends and edits handed to the socket client, written or refused. */
  requests: () => number;
  settle: () => Promise<void>;
}

async function setup(): Promise<Setup> {
  const server = startMemoryServer({
    heartbeatIntervalMs: HEARTBEAT_MS,
    welcome: { userId: USER, featureLevel: 3 },
  });
  const clock = createFakeClock();
  const received: string[] = [];
  const idOf = (seq: number): string =>
    `0190f0a1-0000-7000-8000-${seq.toString().padStart(12, '0')}`;
  let sends = 0;
  server.onRequest('sendMessage', (frame: ClientFrameJson) => {
    received.push(frame.sendMessage?.body ?? '');
    sends += 1;
    return { ack: { id: idOf(sends), seq: sends.toString(), createdAt: '2026-12-25T09:00:00Z' } };
  });
  server.onRequest('editMessage', (frame: ClientFrameJson) => {
    received.push(frame.editMessage?.body ?? '');
    return { ack: { id: frame.editMessage?.messageId ?? '', rev: '1' } };
  });
  const client = createChatClient({
    endpoints: ['ws://n1.corp.example/ws'],
    baseUrl: 'https://yanki.corp.example',
    fetch: () => new Promise(() => undefined),
    getToken: () => Promise.resolve('token'),
    deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
    userId: USER,
    client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
    storage: new MemoryStorage(),
    webSocketFactory: (url) => {
      server.webSocketFactory(url);
      const socket = server.sockets.at(-1);
      if (socket === undefined) throw new Error('no socket');
      const close = socket.close.bind(socket);
      socket.close = (code, reason) => {
        closeLater(socket, clock, () => {
          close(code, reason);
        });
      };
      return socket;
    },
    timers: clock,
    random: seededRandom(7),
  });
  let requests = 0;
  const request = client.ws.request.bind(client.ws);
  client.ws.request = (body, options) => {
    if (body.case !== 'sendMessage' && body.case !== 'editMessage') return request(body, options);
    requests += 1;
    // No answer lets the event loop run again: a client that spins fails the test, not hangs it.
    return requests > SPINNING ? new Promise(() => undefined) : request(body, options);
  };
  const settle = async (): Promise<void> => {
    for (let i = 0; i < 8; i += 1) await flush();
  };
  await client.start();
  await settle();
  expect(client.ws.state).toBe('open');
  return { server, clock, client, received, requests: () => requests, settle };
}

/** How the open connection comes to be closing. */
const CLOSINGS: Record<string, (s: Setup) => Promise<void>> = {
  'a draining node asked for a reconnect': async (s) => {
    s.server.latest().sendReconnect(0, 'draining');
    await s.settle();
  },
  'a Pong did not come': async (s) => {
    s.server.latest().simulateSilence();
    await s.clock.advanceAsync(HEARTBEAT_MS + PONG_TIMEOUT_MS);
  },
  // The client did not start this one, so its state still says open.
  'the server started the close': (s) => {
    const socket = s.server.sockets.at(-1);
    if (socket !== undefined) {
      closeLater(socket, s.clock, () => {
        s.server.dropConnection();
      });
    }
    return Promise.resolve();
  },
};

describe('outbox while the socket is closing', () => {
  for (const [name, startClosing] of Object.entries(CLOSINGS)) {
    it(`tries a send and an edit at most once, then after the next Welcome: ${name}`, async () => {
      const s = await setup();
      const first = await s.client.send(C1, 'first');
      await s.settle();
      expect(s.received).toEqual(['first']);

      await startClosing(s);
      expect(s.server.sockets.at(-1)?.readyState).toBe(WS_CLOSING);
      const before = s.requests();
      await s.client.editMessage(C1, { clientMsgId: first }, 'first, edited');
      await s.client.send(C1, 'second');
      await s.settle();
      // Two entries: each is tried at most once on the closing connection.
      expect(s.requests() - before).toBeLessThanOrEqual(2);
      expect(s.received).toEqual(['first']);
      const inClosing = s.requests();
      await s.clock.advanceAsync(CLOSE_MS - 1);
      expect(s.requests()).toBe(inClosing);

      // The close arrives, and each goes out with the next Welcome, without a wait of its own.
      let opened = 0;
      s.client.ws.on('open', () => {
        opened = s.clock.now();
      });
      for (let i = 0; i < 100 && opened === 0; i += 1) await s.clock.advanceAsync(100);
      await s.settle();
      expect(s.clock.now() - opened).toBeLessThan(100);
      expect([...s.received].sort()).toEqual(['first', 'first, edited', 'second']);
      expect(s.requests()).toBe(inClosing + 2);
      expect(s.client.outbox.list()).toEqual([]);
      s.client.stop();
    });
  }

  it('leaves the open state when the client starts the close, and connect() waits for it', async () => {
    const s = await setup();
    const states: string[] = [];
    s.client.ws.on('stateChange', (state) => states.push(state));
    s.server.latest().sendReconnect(0, 'draining');
    await s.settle();
    expect(s.client.ws.state).toBe('reconnecting');
    expect(s.client.ws.welcome).toBeNull();
    s.client.ws.connect();
    await s.settle();
    expect(s.server.sockets).toHaveLength(1);
    await s.clock.advanceAsync(CLOSE_MS);
    await s.settle();
    expect(states).toEqual(['reconnecting', 'connecting', 'authenticating', 'open']);
    expect(s.server.sockets).toHaveLength(2);
    s.client.stop();
  });

  it('takes no presence and no Focus answer from a connection it is closing', async () => {
    const s = await setup();
    const focusRids: string[] = [];
    let typings = 0;
    // Never answered by itself: the one answer below comes while the socket is closing.
    s.server.onRequest('focus', (frame: ClientFrameJson) => {
      focusRids.push(frame.rid ?? '');
      return undefined;
    });
    s.server.onRequest('typing', () => {
      typings += 1;
      return undefined;
    });
    s.client.focus([C1]).catch(() => undefined);
    await s.settle();
    const old = s.server.latest();
    old.sendReconnect(0, 'draining');
    await s.settle();
    expect(s.server.sockets.at(-1)?.readyState).toBe(WS_CLOSING);
    old.send({
      presenceUpdate: { entries: [{ userId: PEER, status: 'PRESENCE_STATUS_ONLINE' }] },
    });
    old.ack(focusRids[0] ?? '');
    await s.settle();
    expect(s.client.store.getState().presence.size).toBe(0);

    await s.clock.advanceAsync(CLOSE_MS);
    await s.settle();
    expect(s.client.ws.state).toBe('open');
    // Focus went again and has no answer on this connection yet: no typing frame before it.
    expect(focusRids).toHaveLength(2);
    s.client.typing(C1);
    await s.settle();
    expect(typings).toBe(0);
    s.client.stop();
  });

  it('drops a typing signal while the server closes the connection, without an exception', async () => {
    const s = await setup();
    let typings = 0;
    s.server.onRequest('typing', () => {
      typings += 1;
      return undefined;
    });
    s.server.onRequest('focus', () => ({ ack: {} }));
    await s.client.focus([C1]);
    await CLOSINGS['the server started the close']?.(s);
    expect(s.client.ws.state).toBe('open');
    expect(() => {
      s.client.typing(C1);
    }).not.toThrow();
    await s.clock.advanceAsync(CLOSE_MS);
    for (let i = 0; i < 100 && s.server.sockets.length < 2; i += 1) await s.clock.advanceAsync(100);
    await s.settle();
    // The dropped one does not use up the interval: the next key press on the new connection goes.
    s.client.typing(C1);
    await s.settle();
    expect(typings).toBe(1);
    s.client.stop();
  });
});
