import fc from 'fast-check';
import { describe, expect, it } from 'vitest';
import { command, replayParameters, runConvergence } from './convergence.js';

describe('client convergence (property)', () => {
  it('converges to the server under the M2 and M3 disorder, rollbacks, drops and crashes', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.integer(),
        fc.array(command, { minLength: 20, maxLength: 80 }),
        (seed, commands) => runConvergence(seed, commands),
      ),
      { numRuns: Number(process.env.YANKI_PROPERTY_RUNS ?? 100), ...replayParameters() },
    );
  });

  it('reaches both whole-queue overflow outcomes with M3 operations in the queue', async () => {
    // docs/protocol.md "Çıkış kuyruğu taşması" (P20 ao): queued replies drop with the queue (the
    // request ends by its timeout and goes again), and during a replay `ReplayComplete` comes with
    // void cursors or not at all. The same property, the overflow and late-reply rates raised so
    // that a fixed seed reaches every outcome while edits or reactions wait in the queue; every
    // run must still converge (the last edit and reaction of each message are the server's).
    const reached = { droppedOperationReply: 0, voidReplayComplete: 0, absentReplayComplete: 0 };
    await fc.assert(
      fc.asyncProperty(
        fc.integer(),
        fc.array(command, { minLength: 20, maxLength: 80 }),
        (seed, commands) =>
          runConvergence(seed, commands, {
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
            onFault: (event, h) => {
              const queued = h.client.outbox
                .operations()
                .some((op) => op.state === 'pending' && op.kind !== 'delete');
              if (
                event.fault === 'dropped-reply' &&
                ['editMessage', 'addReaction', 'removeReaction'].includes(event.subject)
              )
                reached.droppedOperationReply += 1;
              if (event.fault === 'replay-complete-void' && queued) reached.voidReplayComplete += 1;
              if (event.fault === 'replay-complete-absent' && queued)
                reached.absentReplayComplete += 1;
            },
          }),
      ),
      { numRuns: 250, seed: 7 },
    );
    expect(reached.droppedOperationReply).toBeGreaterThan(0);
    expect(reached.voidReplayComplete).toBeGreaterThan(0);
    expect(reached.absentReplayComplete).toBeGreaterThan(0);
  });
});
