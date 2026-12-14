/**
 * `@yanki/core/calls` — the calls module (docs/m5-plan.md T12): a separate entry, loaded by the app
 * once the chat client runs, measured on its own budget. Nothing of it is part of
 * `createChatClient` or of the web app's first load.
 *
 * @see docs/client-core.md "Aramalar (M5)"
 * @see docs/protocol.md "M5: aramalar, toplantılar, push"
 */
export {
  CALLS_FEATURE_LEVEL,
  createCallsClient,
  LOCATE_AFTER_MS,
  LOCATE_REPEAT_MS,
} from './client.js';
export type { CallParticipant, CallsClient } from './client.js';
export type {
  CallEntry,
  CallKindName,
  CallLimits,
  CallMedia,
  CallMediaPort,
  CallMediaSignal,
  CallOutcomeName,
  CallOutReason,
  CallPlace,
  CallProblem,
  CallResult,
  CallRole,
  CallsClientEvents,
  CallsClientOptions,
  CallsState,
  CallStateName,
  CallView,
  CurrentCall,
} from './types.js';
