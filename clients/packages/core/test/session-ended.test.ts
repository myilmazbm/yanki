import { describe, expect, it } from 'vitest';
import { createFakeClock, flush, startMemoryServer } from '@yanki/test-utils';
import { createChatClient, MemoryStorage } from '../src/index.js';
import type { SessionCheck, SessionEndReason } from '../src/index.js';

/**
 * The session-ended signal (docs/m3-plan.md T13, K11 d, P18 b; docs/protocol.md "Oturumun sona
 * ermesi"): an `Error{UNAUTHENTICATED}` and the 1008 close stop the client, and the app learns
 * why from the session check: `revoked` deletes local data at once, `expired` keeps it.
 */
async function ended(
  check: SessionCheck,
): Promise<{ reason?: SessionEndReason; stopped: boolean }> {
  const clock = createFakeClock();
  const server = startMemoryServer({ autoPong: false });
  const client = createChatClient({
    endpoints: ['ws://n1.corp.example/ws'],
    baseUrl: 'https://yanki.corp.example',
    fetch: () => new Promise(() => undefined),
    getToken: () => Promise.resolve('token'),
    deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
    userId: '0190f0a1-0000-7000-8000-0000000000a1',
    client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
    storage: new MemoryStorage(),
    webSocketFactory: server.webSocketFactory,
    timers: clock,
    checkSession: () => Promise.resolve(check),
  });
  const result: { reason?: SessionEndReason; stopped: boolean } = { stopped: false };
  client.on('sessionEnded', (reason) => {
    result.reason = reason;
    result.stopped = client.ws.state === 'closed';
  });
  try {
    await client.start();
    for (let i = 0; i < 20 && client.ws.state !== 'open'; i += 1) await flush();
    server.latest().send({
      id: '0190f0a1-0000-7000-8000-00000000e001',
      error: { code: 'ERROR_CODE_UNAUTHENTICATED', message: 'The session has been revoked.' },
    });
    server.latest().close(1008, 'Unauthenticated');
    for (let i = 0; i < 20 && result.reason === undefined; i += 1) await flush();
    // Shut down: no storage write of this client is in flight afterwards.
    await client.shutdown();
    return result;
  } finally {
    clock.clearAll();
    await server.close();
  }
}

describe('session ended', () => {
  it('reports a revoked session', async () => {
    expect(await ended({ status: 'none', reason: 'revoked' })).toEqual({
      reason: 'revoked',
      stopped: true,
    });
  });

  it('reports an expired session when no reason is given', async () => {
    expect(await ended({ status: 'none' })).toEqual({ reason: 'expired', stopped: true });
  });
});
