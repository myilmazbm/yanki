// The platform's network signal (docs/protocol.md "Yeniden bağlanma ve resume" and the heartbeat
// table): no climbing backoff while it says offline, the pending attempt moved into [0, 2 s) when
// it says online, the backoff resumed after a failed early attempt, and a probe of the open link
// on every change. A client without a signal is the rest of this suite (reconnect, heartbeat).
import { describe, expect, it } from 'vitest';
import type { NetworkMonitor } from '../src/index.js';
import { createHarness } from './helpers.js';

/** `random() === 0.5` cancels the jitter exactly, so a delay equals its base. */
const NO_JITTER = (): number => 0.5;

function fakeNetwork(initial: boolean): NetworkMonitor & { set(online: boolean): void } {
  let online = initial;
  const listeners = new Set<(online: boolean) => void>();
  return {
    get online() {
      return online;
    },
    subscribe(listener) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    set(next) {
      online = next;
      for (const listener of listeners) listener(next);
    },
  };
}

describe('network signal', () => {
  it('offline: only the maximum interval, no climb; back: [0, 2 s), then the backoff where it stood', async () => {
    const network = fakeNetwork(true);
    const harness = createHarness({
      client: { random: NO_JITTER, network },
      server: { autoWelcome: false },
    });
    try {
      // Every handshake fails (the node cannot be reached).
      harness.server.onRequest('hello', (_frame, connection) => {
        connection.drop();
        return undefined;
      });
      harness.client.connect();
      await harness.waitUntil(() => harness.reconnects.length >= 3, { stepMs: 250 });
      expect(harness.reconnects.map((info) => info.delayMs)).toEqual([500, 1_000, 2_000]);

      // The signal says there is no network: the next failures wait the maximum interval and
      // the counter stays at 3.
      network.set(false);
      await harness.waitUntil(() => harness.reconnects.length >= 6, {
        maxMs: 200_000,
        stepMs: 500,
      });
      const offline = harness.reconnects.slice(3, 6);
      expect(offline.map((info) => info.delayMs)).toEqual([30_000, 30_000, 30_000]);
      expect(offline.map((info) => info.attempt)).toEqual([3, 3, 3]);

      // The network is back: the pending attempt moves to 1 s (0.5 × 2 s), not the 30 s left.
      const connections = harness.server.connections.length;
      network.set(true);
      await harness.advance(999);
      expect(harness.server.connections).toHaveLength(connections);
      await harness.advance(1);
      await harness.waitUntil(() => harness.server.connections.length > connections, {
        maxMs: 100,
        stepMs: 1,
      });
      // That attempt failed too: the backoff goes on from 3 (4 s), it does not start over.
      await harness.waitUntil(() => harness.reconnects.length >= 7, { maxMs: 100, stepMs: 1 });
      expect(harness.reconnects[6]).toMatchObject({ delayMs: 4_000, attempt: 4 });
    } finally {
      await harness.dispose();
    }
  });

  it('a pending attempt due sooner than the window keeps its moment', async () => {
    const network = fakeNetwork(true);
    const harness = createHarness({
      client: { random: () => 0.9, network },
      server: { autoWelcome: false },
    });
    try {
      harness.server.onRequest('hello', (_frame, connection) => {
        connection.drop();
        return undefined;
      });
      harness.client.connect();
      // The first retry is due in 0.5 s × 1.16 = 580 ms; a move would put it at 1.8 s.
      await harness.waitUntil(() => harness.reconnects.length >= 1, { stepMs: 1 });
      const connections = harness.server.connections.length;
      network.set(false);
      network.set(true);
      await harness.advance(600);
      expect(harness.server.connections.length).toBeGreaterThan(connections);
    } finally {
      await harness.dispose();
    }
  });

  it('a change of the signal probes the open link: a dead one drops after 3 s, a live one stays', async () => {
    const network = fakeNetwork(true);
    const harness = createHarness({ client: { random: NO_JITTER, network } });
    try {
      await harness.open();
      const connection = harness.server.latest();

      // A change while the link works: one more Ping at once, its Pong comes, nothing happens.
      network.set(false);
      await harness.settle();
      expect(connection.received.filter((frame) => 'ping' in frame)).toHaveLength(1);
      await harness.advance(3_000);
      expect(harness.client.state).toBe('open');

      // A change while the link is dead: dropped 3 s later (not at the heartbeat's deadline).
      harness.server.simulateSilence();
      network.set(true);
      await harness.advance(2_999);
      expect(harness.client.state).toBe('open');
      await harness.advance(1);
      expect(harness.client.state).toBe('reconnecting');
      expect(harness.errors.some((error) => error.reason === 'heartbeat')).toBe(true);
      // The uncontrolled-drop path: the first attempt within [0, 2 s).
      expect(harness.reconnects).toHaveLength(1);
      expect(harness.reconnects[0]?.delayMs).toBe(1_000);
    } finally {
      await harness.dispose();
    }
  });
});
