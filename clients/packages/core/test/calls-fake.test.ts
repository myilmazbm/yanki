import { describe, expect, it } from 'vitest';
import { createFakeCallsClient } from './calls/fake.js';

/**
 * The exported fake answers a hang-up and a late request as the protocol does, so that an
 * interface test cannot pin an outcome the real entry never gives: a leave on a ringing row is a
 * decline, a leave or decline after the ring is over changes nothing (P17), and an id staged again
 * is live again.
 */
describe('FakeCallsClient', () => {
  it('declines on a leave while ringing and answers the present state once the ring is over', async () => {
    const fake = createFakeCallsClient();
    fake.ring({ id: 'a' });
    const hangUp = await fake.leave('a');
    expect(hangUp.ok && hangUp.call).toMatchObject({
      me: 'declined',
      state: 'ended',
      outcome: 'declined',
    });

    fake.ring({ id: 'b' });
    fake.stopRinging('b', 'deadline');
    const late = await fake.leave('b');
    expect(late.ok && late.call).toMatchObject({ me: 'missed', state: 'ended', outcome: 'missed' });

    fake.ring({ id: 'g', kind: 'group', state: 'active' });
    fake.stopRinging('g', 'deadline');
    const lateGroup = await fake.leave('g');
    expect(lateGroup.ok && lateGroup.call).toMatchObject({ me: 'missed', state: 'active' });
    expect(fake.getState().calls.map((c) => c.id)).toEqual(['g']);
  });

  it('forgets an ended view when the test stages the same id again', async () => {
    const fake = createFakeCallsClient();
    fake.ring({ id: 'a' });
    fake.stopRinging('a', 'cancelled');
    fake.ring({ id: 'a' });
    const declined = await fake.decline('a');
    expect(declined.ok && declined.call).toMatchObject({ me: 'declined', outcome: 'declined' });
  });
});
