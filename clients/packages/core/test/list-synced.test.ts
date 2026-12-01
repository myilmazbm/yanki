import { expect, it } from 'vitest';
import { createChatHarness } from './chat-harness.js';

// `ChatState.listSynced`: a link to a conversation the device does not hold says "not found" only
// once the server's list was read; a `/sync` that failed while the connection was up proves nothing.
it('sets listSynced only when a /sync answered and was applied', async () => {
  const harness = createChatHarness({ chaos: { httpFailure: 1 } });
  try {
    await harness.start();
    // Several attempts, every one answered 503 while the connection is up.
    await harness.advance(10_000);
    expect(harness.client.ws.state).toBe('open');
    expect(harness.client.store.getState().listSynced).toBe(false);

    harness.server.chaos = {};
    for (let i = 0; i < 60 && !harness.client.store.getState().listSynced; i += 1) {
      await harness.advance(1_000);
    }
    expect(harness.client.store.getState().listSynced).toBe(true);
  } finally {
    harness.dispose();
  }
});
