// The effective feature level before the first Welcome of a page load (docs/m3-plan.md P19 g as
// amended by P20 ct): the level of this user's last Welcome on the device is used until the next
// Welcome says otherwise; with nothing remembered it is unknown. M3 requests on the wire still wait
// for a connection whose own Welcome announced 3 (rule 6).
import type { FakeClock, MemoryServer } from '@yanki/test-utils';
import { createFakeClock, flush, startMemoryServer } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import { createChatClient, isYankiFeatureLevelError, MemoryStorage } from '../src/index.js';
import type { ChatClient, WebSocketFactory } from '../src/index.js';
import { seededRandom } from './helpers.js';

const USER = '0190f0a1-0000-7000-8000-00000000a11c';
const OTHER_USER = '0190f0a1-0000-7000-8000-00000000b0b0';
const C1 = '0190f0a1-0000-7000-8000-0000000000c1';
const M1 = '0190f0a1-0000-7000-8000-0000000000e1';

/** Where the client connects: a node (with its Welcome level), or nowhere useful yet. */
interface Network {
  clock: FakeClock;
  storage: MemoryStorage;
  /** The node's Welcome; its `featureLevel` may change between connections. */
  welcome: { userId: string; featureLevel: number };
  node: MemoryServer;
  /** Accepts the Hello and never answers: no Welcome while `online` is false. */
  silent: MemoryServer;
  online: boolean;
  edits: string[];
  client(userId?: string): ChatClient;
  settle(): Promise<void>;
}

function network(): Network {
  const clock = createFakeClock();
  const welcome = { userId: USER, featureLevel: 3 };
  const net: Network = {
    clock,
    storage: new MemoryStorage(),
    welcome,
    node: startMemoryServer({ welcome }),
    silent: startMemoryServer({ autoWelcome: false }),
    online: true,
    edits: [],
    client(userId = USER) {
      const factory: WebSocketFactory = (url) =>
        (net.online ? net.node : net.silent).webSocketFactory(url);
      return createChatClient({
        endpoints: ['ws://n1.corp.example/ws'],
        baseUrl: 'https://yanki.corp.example',
        // Every HTTP call fails as it does offline.
        fetch: () => Promise.reject(new TypeError('Failed to fetch')),
        getToken: () => Promise.resolve('token'),
        deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
        userId,
        client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
        storage: net.storage,
        webSocketFactory: factory,
        timers: {
          setTimeout: (handler, ms) => clock.setTimeout(handler, ms),
          clearTimeout: (handle) => {
            clock.clearTimeout(handle);
          },
          now: () => clock.now(),
        },
        random: seededRandom(3),
      });
    },
    async settle() {
      for (let i = 0; i < 8; i += 1) await flush();
    },
  };
  net.node.onRequest('editMessage', (frame) => {
    net.edits.push(frame.editMessage?.body ?? '');
    return { ack: { rev: '2' } };
  });
  return net;
}

async function waitOpen(net: Network, client: ChatClient): Promise<void> {
  for (let i = 0; i < 200 && client.ws.state !== 'open'; i += 1) {
    await net.clock.advanceAsync(250);
    await net.settle();
  }
  await net.settle();
  expect(client.ws.state).toBe('open');
}

describe('feature level before the first Welcome (P20 ct)', () => {
  it('is unknown with nothing remembered, then the last Welcome level until the next one', async () => {
    const net = network();
    const first = net.client();
    await first.start();
    // A first load on this device: no level known, and no reason to give either.
    expect(first.store.getState()).toMatchObject({ featureLevel: 0, featureLevelKnown: false });
    await waitOpen(net, first);
    expect(first.store.getState()).toMatchObject({ featureLevel: 3, featureLevelKnown: true });
    first.stop();
    await net.settle();

    // A reload while no Welcome comes (offline): the remembered level opens the M3 views at once.
    net.online = false;
    const reload = net.client();
    await reload.start();
    await net.settle();
    expect(reload.store.getState()).toMatchObject({ featureLevel: 3, featureLevelKnown: true });
    // An M3 read is sent and fails like any read offline: not as a feature that is missing.
    const read = await reload.teamsApi.list().catch((error: unknown) => error);
    expect(isYankiFeatureLevelError(read)).toBe(false);
    // An edit is queued; nothing goes on the wire without a connection that announced 3.
    await reload.editMessage(C1, { messageId: M1 }, 'edited offline');
    await net.settle();
    expect(net.edits).toEqual([]);

    // The node was rolled back and announces 2: the level drops, the edit waits (rule 6).
    net.welcome.featureLevel = 2;
    net.online = true;
    net.silent.dropConnection();
    await waitOpen(net, reload);
    expect(reload.store.getState()).toMatchObject({ featureLevel: 2, featureLevelKnown: true });
    expect(net.edits).toEqual([]);
    expect(await net.storage.listOperations()).toHaveLength(1);

    // A connection that announces 3 again sends what waited.
    net.welcome.featureLevel = 3;
    net.node.dropConnection();
    await net.settle();
    await waitOpen(net, reload);
    expect(net.edits).toEqual(['edited offline']);
    reload.stop();
    await net.settle();
  });

  it('remembers a lower level too, and nothing for another user on the device', async () => {
    const net = network();
    net.welcome.featureLevel = 2;
    const first = net.client();
    await first.start();
    await waitOpen(net, first);
    first.stop();
    await net.settle();

    net.online = false;
    const reload = net.client();
    await reload.start();
    // A node really announced 2 the last time: "not updated yet" is true before the Welcome.
    expect(reload.store.getState()).toMatchObject({ featureLevel: 2, featureLevelKnown: true });
    reload.stop();
    await net.settle();

    const other = net.client(OTHER_USER);
    await other.start();
    expect(other.store.getState()).toMatchObject({ featureLevel: 0, featureLevelKnown: false });
    other.stop();
  });
});
