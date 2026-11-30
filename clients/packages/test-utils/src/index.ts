/**
 * `@yanki/test-utils` — everything needed to test a Yanki client without a server.
 *
 * - {@link startMemoryServer} — in-process transport + scriptable protocol (default choice).
 * - {@link startMockServer} — the same protocol over real `ws` sockets.
 * - {@link createFakeClock} — virtual `TimerHost`, so hours of backoff pass instantly.
 * - {@link loadWsFixtures} / {@link replayFixture} — the `api/fixtures/ws/*.json` golden runner.
 * - {@link startFakeChatServer} — the stateful fake chat server (the reference server behind
 *   in-process sockets and a `fetch`, with live-path faults) for client correctness tests.
 * - {@link loadFlowFixtures} / {@link runFlow} / {@link ReferenceServer} — the v2 flow parser
 *   (`api/fixtures/ws` normalised + `api/fixtures/chat`), the server-side flow runner and the
 *   minimal reference server every M2 flow is executed against once.
 *
 * This package deliberately does not depend on `@yanki/core`; see `src/types.ts`.
 */

export { createFakeClock, DEFAULT_CLOCK_START_MS, flush } from './clock.js';
export type { FakeClock } from './clock.js';

export {
  ackFrame,
  clientFrameCase,
  errorFrame,
  pongFrame,
  reconnectFrame,
  resyncRequiredFrame,
  testUuidV7,
  timestampJson,
  welcomeFrame,
} from './frames.js';

export type { ClientFrameCase } from './frames.js';

export { describeMatcher, frameMatches, matchStructural } from './match.js';

export { MockServerCore, MockSession } from './server-core.js';
export type { ConnectionSink } from './server-core.js';

export { MemorySocket, startMemoryServer } from './memory-server.js';
export type { MemoryServer } from './memory-server.js';

export { startMockServer } from './mock-server.js';
export type { MockServer, MockServerStartOptions } from './mock-server.js';

export {
  expectedClientStateAfterClose,
  findFixturesDir,
  frameBodyKey,
  helloProfile,
  loadWsFixtures,
  replayFixture,
} from './fixtures.js';
export type {
  ReplayContext,
  ReplayResult,
  WsFixture,
  WsFixtureClose,
  WsFixtureDirection,
  WsFixtureEntry,
  WsFixtureHelloProfile,
} from './fixtures.js';

export type {
  CloseEventLike,
  ExpectFrameOptions,
  FrameMatcher,
  MessageEventLike,
  MockAuthResult,
  MockConnection,
  MockServerControl,
  MockServerOptions,
  ReceivedFrame,
  TimerHostLike,
  WebSocketFactory,
  WebSocketLike,
} from './types.js';

export {
  EXACT_KEY,
  FLOW_LIMIT_KEYS,
  V1_ACTOR,
  findFixturesRoot,
  flowFromWsFixture,
  loadFlowFixtures,
  parseFlowFixture,
} from './flow.js';
export type {
  FlowFixture,
  FlowHttpRequest,
  FlowHttpResponse,
  FlowLimitKey,
  FlowMessagesExpectation,
  FlowClientView,
  FlowSeed,
  FlowSeedConversation,
  FlowSeedMember,
  FlowSeedMessageBatch,
  FlowSeedTeam,
  FlowSeedUserInfo,
  FlowServerAction,
  FlowStep,
} from './flow.js';

export {
  auditDigest,
  auditDigestText,
  matchFlow,
  seedAuditRows,
  substitute,
} from './flow-match.js';
export type { AuditRow, FlowValues } from './flow-match.js';

export { referenceFlowTarget, runFlow } from './flow-runner.js';
export type {
  FlowConnection,
  FlowHttpResult,
  FlowInbound,
  FlowRunResult,
  FlowSeedIds,
  FlowTarget,
} from './flow-runner.js';

export { DEFAULT_REFERENCE_LIMITS, ReferenceServer } from './reference-server.js';
export type {
  ReferenceHttpResponse,
  ReferenceLimits,
  ReferenceOutbound,
  ReferenceSeedIds,
} from './reference-server.js';

export { FakeChatActor, FakeChatServer, startFakeChatServer } from './fake-chat-server.js';
export type {
  FakeChatChaos,
  FakeChatServerOptions,
  FakeChatStats,
  FakeHttpInit,
  FakeHttpResponse,
  FakeMessageJson,
  FakeTruth,
} from './fake-chat-server.js';
