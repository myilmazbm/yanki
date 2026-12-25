import { describe, expect, it } from 'vitest';
import { createChatHarness } from './chat-harness.js';

/** docs/protocol.md "Üyelik ipuçları": the hint of a channel role goes to the person concerned alone. */
describe('a channel role change', () => {
  it.each(['mine', 'another member’s'])('%s: who asks for a /sync', async (whose) => {
    const h = createChatHarness();
    const owner = h.server.addUser('owner');
    const other = h.server.addUser('other');
    const { teamId } = h.server.createTeam(owner, 'team', [h.userId, other]);
    const channel = h.server.createChannel(owner, teamId, 'channel');
    h.server.httpOk(owner, 'POST', `/api/v1/channels/${channel}/members`, {
      userIds: [h.userId, other],
    });
    await h.start();
    await h.advance(5_000);
    const mine = whose === 'mine';
    const path = `/api/v1/channels/${channel}/members/${mine ? h.userId : other}/role`;
    for (const role of ['admin', 'member'] as const) {
      const before = h.syncsServed;
      h.server.httpOk(owner, 'PUT', path, { role });
      await h.settle();
      await h.advance(3_000);
      expect(h.syncsServed - before).toBe(mine ? 1 : 0);
      const c = h.client.engine.conversation(channel);
      expect(c?.role).toBe(mine ? role : 'member');
      expect(c?.membersStale).toBe(true);
    }
    h.dispose();
  });
});
