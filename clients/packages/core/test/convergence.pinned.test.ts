import { describe, it } from 'vitest';
import { runConvergence } from './convergence.js';
import type { Command } from './convergence.js';

/**
 * Runs of the convergence property that once failed, pinned by their seed and shrunk commands so
 * that a change of the property's command set or of its random draws cannot lose them.
 */
describe('client convergence (pinned runs)', () => {
  it('an own reply re-sent by a node below level 3 (no parentId) does not move the read cursor', async () => {
    // Found on main (property seed 288890485): the held message is a reply; parentId never changes.
    await runConvergence(506963352, [
      { kind: 'wait', ms: 0 },
      { kind: 'client-send', conversation: 0 },
      { kind: 'other-mention', conversation: 1, actor: 0, everyone: false },
      { kind: 'other-reply', conversation: 1, actor: 0, pick: 0 },
      { kind: 'client-reply', conversation: 1, pick: 0 },
      { kind: 'new-group', actor: 0 },
      { kind: 'other-reply', conversation: 0, actor: 0, pick: 0 },
      { kind: 'client-edit', conversation: 0, pick: 0 },
      { kind: 'level' },
      { kind: 'wait', ms: 0 },
      { kind: 'crash' },
      { kind: 'wait', ms: 0 },
      { kind: 'other-reply', conversation: 0, actor: 0, pick: 0 },
      { kind: 'wait', ms: 0 },
      { kind: 'other-reply', conversation: 0, actor: 0, pick: 0 },
      { kind: 'other-reply', conversation: 0, actor: 0, pick: 0 },
      { kind: 'other-react', conversation: 0, actor: 0, pick: 0, emoji: 0, add: false },
      { kind: 'other-delete', conversation: 0, actor: 0, pick: 0 },
      { kind: 'client-react', conversation: 0, pick: 0, emoji: 0, add: false },
      { kind: 'wait', ms: 0 },
      { kind: 'other-send', conversation: 0, actor: 0 },
      { kind: 'level' },
      { kind: 'other-delete', conversation: 0, actor: 0, pick: 0 },
      { kind: 'client-react', conversation: 0, pick: 0, emoji: 0, add: false },
    ] as Command[]);
  });

  it('a loss audit difference from a visibility frontier not read yet is not reported as a loss', async () => {
    // Found on main (property seed -947409332): removed and re-added without history after the
    // last /sync, then an audit while caught up. The server's digest leaves out what the client
    // still holds below the new frontier; the audit reconciles (/sync) before its fill.
    await runConvergence(3, [
      { kind: 'other-send', conversation: 3, actor: 0 },
      { kind: 'drop' },
      { kind: 'wait', ms: 0 },
      { kind: 'membership', conversation: 1, includeHistory: false },
      { kind: 'membership', conversation: 1, includeHistory: false },
      { kind: 'audit' },
      { kind: 'client-edit', conversation: 0, pick: 0 },
      { kind: 'client-mention', conversation: 0, everyone: false },
      { kind: 'client-react', conversation: 0, pick: 0, emoji: 0, add: false },
      { kind: 'client-send', conversation: 0 },
      { kind: 'other-delete', conversation: 0, actor: 0, pick: 0 },
      { kind: 'other-delete', conversation: 0, actor: 0, pick: 0 },
      { kind: 'crash' },
      { kind: 'client-react', conversation: 0, pick: 0, emoji: 0, add: false },
      { kind: 'other-edit', conversation: 0, actor: 0, pick: 0 },
      { kind: 'other-send', conversation: 0, actor: 0 },
      { kind: 'client-edit', conversation: 0, pick: 0 },
      { kind: 'other-send', conversation: 0, actor: 0 },
      { kind: 'other-send', conversation: 0, actor: 0 },
      { kind: 'new-group', actor: 0 },
      { kind: 'client-thread', conversation: 0, pick: 0 },
      { kind: 'client-reply', conversation: 0, pick: 0 },
      { kind: 'wait', ms: 0 },
      { kind: 'client-send', conversation: 0 },
      { kind: 'other-mention', conversation: 0, actor: 0, everyone: false },
    ] as Command[]);
  });

  it('a hole below a visibility frontier the client was not told of is closed by a fill', async () => {
    // Removed and added back without the history: the fill's empty page closed nothing, and its own
    // commit asked for the fill again at 0 ms, so the clock never moved on.
    await runConvergence(1712488426, [
      { kind: 'audit' },
      { kind: 'client-send', conversation: 0 },
      { kind: 'wait', ms: 0 },
      { kind: 'audit' },
      { kind: 'other-send', conversation: 0, actor: 0 },
      { kind: 'client-react', conversation: 0, pick: 0, emoji: 0, add: false },
      { kind: 'client-reply', conversation: 1, pick: 0 },
      { kind: 'other-delete', conversation: 0, actor: 0, pick: 0 },
      { kind: 'client-send', conversation: 0 },
      { kind: 'other-send', conversation: 0, actor: 0 },
      { kind: 'device-read', conversation: 0 },
      { kind: 'other-send', conversation: 0, actor: 0 },
      { kind: 'device-send', conversation: 0 },
      { kind: 'level' },
      { kind: 'device-read', conversation: 0 },
      { kind: 'client-reply', conversation: 0, pick: 0 },
      { kind: 'device-send', conversation: 0 },
      { kind: 'other-send', conversation: 0, actor: 0 },
      { kind: 'membership', conversation: 0, includeHistory: false },
      { kind: 'client-edit', conversation: 0, pick: 0 },
      { kind: 'membership', conversation: 0, includeHistory: false },
      { kind: 'client-react', conversation: 0, pick: 0, emoji: 0, add: false },
    ] as Command[]);
  });

  it('an edit queued on a clientMsgId after a page stored the message keeps its order', async () => {
    // The send's Ack was dropped by a whole-queue overflow; a fill stored the message first.
    await runConvergence(
      -2130051059,
      [
        { kind: 'other-send', conversation: 3, actor: 0 },
        { kind: 'other-send', conversation: 0, actor: 0 },
        { kind: 'device-read', conversation: 0 },
        { kind: 'wait', ms: 1 },
        { kind: 'client-edit', conversation: 0, pick: 0 },
        { kind: 'client-send-edit', conversation: 1 },
        { kind: 'audit' },
        { kind: 'client-reply', conversation: 0, pick: 0 },
        { kind: 'other-send', conversation: 0, actor: 0 },
        { kind: 'client-send-edit', conversation: 0 },
        { kind: 'client-thread', conversation: 0, pick: 0 },
        { kind: 'client-jump', conversation: 3, pick: 0 },
        { kind: 'client-send', conversation: 0 },
        { kind: 'device-send', conversation: 0 },
        { kind: 'other-reply', conversation: 0, actor: 0, pick: 0 },
        { kind: 'other-delete', conversation: 0, actor: 0, pick: 0 },
        { kind: 'membership', conversation: 0, includeHistory: false },
        { kind: 'client-send', conversation: 0 },
        { kind: 'client-send', conversation: 0 },
        { kind: 'other-reply', conversation: 0, actor: 0, pick: 0 },
        { kind: 'other-send', conversation: 0, actor: 0 },
        { kind: 'device-send', conversation: 0 },
        { kind: 'other-delete', conversation: 0, actor: 0, pick: 0 },
        { kind: 'client-edit', conversation: 1, pick: 0 },
      ] as Command[],
      {
        chaos: {
          loss: 0.2,
          duplicate: 0.2,
          reorder: 0.25,
          httpFailure: 0.15,
          overflow: 0.3,
          ackLate: 0.6,
          liveThread: 0.5,
          unknownFrames: 0.05,
        },
      },
    );
  });

  it('a loss audit difference is not reported when the /sync that would explain it failed', async () => {
    // Removed and added back without the history; the /sync the audit asked for answered 503.
    await runConvergence(10, [
      { kind: 'wait', ms: 851 },
      { kind: 'client-send', conversation: 2 },
      { kind: 'client-send', conversation: 0 },
      { kind: 'client-edit', conversation: 0, pick: 23 },
      { kind: 'membership', conversation: 2, includeHistory: false },
      { kind: 'membership', conversation: 0, includeHistory: false },
      { kind: 'audit' },
    ] as Command[]);
  });

  it('a message read from a node below level 3 keeps its defaults through a removal during the upgrade', async () => {
    // Both membership hints were lost: the client kept what it had read from the M2 node.
    await runConvergence(12, [
      { kind: 'level' },
      { kind: 'other-future-kind', conversation: 1, actor: 0 },
      { kind: 'client-send', conversation: 1 },
      { kind: 'wait', ms: 2959 },
      { kind: 'other-send', conversation: 1, actor: 1 },
      { kind: 'membership', conversation: 3, includeHistory: false },
      { kind: 'level' },
      { kind: 'membership', conversation: 1, includeHistory: true },
    ] as Command[]);
  });
});
