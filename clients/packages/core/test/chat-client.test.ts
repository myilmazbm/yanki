import { describe, expect, it } from 'vitest';
import { clientView, createChatHarness, divergence } from './chat-harness.js';

describe('chat client against the fake chat server', () => {
  it('converges on a quiet network', async () => {
    const h = createChatHarness();
    try {
      const bob = h.server.addUser('bob');
      const group = h.server.createGroup(bob, [h.userId], 'Ekip');
      await h.start();
      await h.advance(100);
      const actor = h.server.actor(bob);
      for (let i = 0; i < 3; i += 1) actor.send(group, `bob ${i.toString()}`);
      await h.client.send(group, 'merhaba');
      await h.client.send(group, 'nasılsın');
      await h.settle();
      await h.quiesce();
      expect(divergence(h.server.truth(h.userId), await clientView(h.storage))).toEqual([]);
      const messages = await h.client.listMessages(group, { limit: 100 });
      expect(messages.map((m) => m.body)).toEqual([
        'bob 0',
        'bob 1',
        'bob 2',
        'merhaba',
        'nasılsın',
      ]);
    } finally {
      h.dispose();
    }
  });
});
