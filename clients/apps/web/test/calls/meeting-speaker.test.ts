// The speaker view's rule (features/calls/meeting/speaker.ts): no jump at a cough, no jump while
// the one shown still speaks, a person who left is replaced; and one shared screen at a time.
import { describe, expect, test } from 'vitest';
import {
  firstShare,
  followSpeaker,
  NO_SPEAKER,
  STAY_AT_LEAST_MS,
  TAKE_AFTER_MS,
} from '../../src/features/calls/meeting/speaker.ts';
import type { SpeakerState } from '../../src/features/calls/meeting/speaker.ts';

const PEOPLE = ['a', 'b', 'c'];

/** Runs the rule every 500 ms from `from` to `to` with `speaking`. */
function run(state: SpeakerState, from: number, to: number, speaking: string[]): SpeakerState {
  let next = state;
  for (let now = from; now <= to; now += 500)
    next = followSpeaker(next, PEOPLE, new Set(speaking), now);
  return next;
}

describe('the speaker view', () => {
  test('starts with the first person, then turns only to someone who spoke long enough', () => {
    let state = followSpeaker(NO_SPEAKER, PEOPLE, new Set(), 0);
    expect(state.main).toBe('a');
    // A cough: b speaks for a second; the view stays.
    state = run(state, STAY_AT_LEAST_MS, STAY_AT_LEAST_MS + 1_000, ['b']);
    state = run(state, STAY_AT_LEAST_MS + 1_500, STAY_AT_LEAST_MS + 3_000, []);
    expect(state.main).toBe('a');
    // b speaks on: after TAKE_AFTER_MS the view turns to b.
    state = run(state, 10_000, 10_000 + TAKE_AFTER_MS, ['b']);
    expect(state.main).toBe('b');
  });

  test('never while the one shown speaks, and never sooner than the stay after a turn', () => {
    let state = followSpeaker(NO_SPEAKER, PEOPLE, new Set(), 0);
    state = run(state, 10_000, 12_000, ['a', 'b']);
    expect(state.main).toBe('a');
    state = run(state, 12_500, 14_000, ['b']);
    expect(state.main).toBe('b');
    const turned = state.since;
    // c speaks at once after the turn: b stays for STAY_AT_LEAST_MS.
    state = run(state, turned + 500, turned + STAY_AT_LEAST_MS - 500, ['c']);
    expect(state.main).toBe('b');
    state = run(state, turned + STAY_AT_LEAST_MS, turned + STAY_AT_LEAST_MS, ['c']);
    expect(state.main).toBe('c');
  });

  test('the one shown left: the longest speaker takes the place at once', () => {
    let state = run(NO_SPEAKER, 0, 2_000, ['c']);
    state = followSpeaker(state, ['b', 'c'], new Set(['c']), 2_500);
    expect(state.main).toBe('c');
  });

  test('two shares at once: every device shows the same one', () => {
    expect(firstShare(['u-2', 'u-1'])).toBe('u-1');
    expect(firstShare(['u-1', 'u-2'])).toBe('u-1');
    expect(firstShare([])).toBeUndefined();
  });
});
