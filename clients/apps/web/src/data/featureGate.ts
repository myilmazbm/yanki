import { FEATURE_LEVEL_M3 } from '@yanki/core';
import type { ChatState } from '@yanki/core';
import { useChatSelector } from '@yanki/hooks';

/**
 * Where the M3 controls stand (docs/m3-plan.md P19 g as amended by P20 ct): `open` at the effective
 * level 3; `unknown` while no level is known (a first load on this device until its first
 * `Welcome`): the controls are simply not there yet and no reason is given; `closed` when a node
 * announced a lower level (now, or the last time on this device): the controls are off and the
 * screen says the server is not updated yet. That sentence is shown in this state only.
 */
export type M3Gate = 'open' | 'unknown' | 'closed';

const gateOf = (state: ChatState): M3Gate =>
  state.featureLevel >= FEATURE_LEVEL_M3 ? 'open' : state.featureLevelKnown ? 'closed' : 'unknown';

/** The {@link M3Gate} of the running client. */
export function useM3Gate(): M3Gate {
  return useChatSelector(gateOf);
}
