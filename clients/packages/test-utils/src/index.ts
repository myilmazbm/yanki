/**
 * `@yanki/test-utils` — everything needed to test a Yanki client without a server.
 *
 * - {@link startMemoryServer} — in-process transport + scriptable protocol (default choice).
 * - {@link startMockServer} — the same protocol over real `ws` sockets.
 * - {@link createFakeClock} — virtual `TimerHost`, so hours of backoff pass instantly.
 * - {@link loadWsFixtures} / {@link replayFixture} — the `api/fixtures/ws/*.json` golden runner.
 * - {@link startFakeChatServer} — the stateful fake chat server (the reference server behind
 *   in-process sockets and a `fetch`, with live-path faults, hint classes, unknown frames and a
 *   feature-level switch) for client correctness tests; reproducible from a seed.
 * - {@link loadFlowFixtures} / {@link runFlow} / {@link ReferenceServer} — the v2 flow parser
 *   (`api/fixtures/ws` normalised + `api/fixtures/chat`), the server-side flow runner and the
 *   reference server (feature level 3) every server-replayable flow is executed against once.
 * - {@link seedClientFlow} / {@link ClientFlowValues} / {@link clientFlowSteps} /
 *   {@link clientFlowGate} — the harness side of the client flow runner.
 * - {@link loadContractLock} / {@link frozenClientOnlyFlows} — the v1 freeze
 *   (`api/fixtures/v1.lock.json`) as the client core's harness checks it.
 *
 * This package deliberately does not depend on `@yanki/core`; see `src/types.ts`.
 */

export { createFakeClock, DEFAULT_CLOCK_START_MS, flush } from './clock.js';
export type { FakeClock } from './clock.js';

export {
  ackFrame,
  clientFrameCase,
  createIdSource,
  errorFrame,
  pongFrame,
  reconnectFrame,
  resyncRequiredFrame,
  seededRandom,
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
  CLIENT_FLOW_WAITING_PACKAGE,
  ClientFlowValues,
  clientFlowGate,
  clientFlowSteps,
  seedClientFlow,
} from './client-flow.js';
export type { ClientFlowGate, ClientFlowSeed, ClientFlowStep } from './client-flow.js';

export {
  CLIENT_VIEW_KEYS,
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
  FlowMediaEvent,
  FlowMessagesExpectation,
  FlowClientView,
  FlowSeed,
  FlowSeedConversation,
  FlowSeedMember,
  FlowSeedMessageBatch,
  FlowSeedTeam,
  FlowSeedUserInfo,
  FlowScanVerdict,
  FlowServerAction,
  FlowStep,
} from './flow.js';

export { frozenClientOnlyFlows, loadContractLock, lockPath } from './contract-lock.js';
export type { ContractLock } from './contract-lock.js';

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
  FlowServerActionDetail,
  FlowTarget,
} from './flow-runner.js';

export {
  DEFAULT_REFERENCE_LIMITS,
  REFERENCE_FEATURE_LEVEL,
  attachmentListBytes,
  DEFAULT_BLOCKED_EXTENSIONS,
  ReferenceServer,
} from './reference-server.js';
export type {
  ReferenceFilePolicy,
  ReferenceHttpRequest,
  ReferenceHttpResponse,
  ReferenceLimits,
  ReferenceOutbound,
  ReferenceSeedIds,
  ReferenceServerOptions,
  RequestKind,
} from './reference-server.js';

export {
  allowedMyReaction,
  FakeChatActor,
  FakeChatRefusal,
  FakeChatServer,
  startFakeChatServer,
} from './fake-chat-server.js';
export type {
  FakeChatChaos,
  FakeChatEvent,
  FakeChatServerOptions,
  FakeChatStats,
  FakeHttpInit,
  FakeUploadCut,
  FakeUploadInit,
  FakeUploadRequest,
  FakeHttpResponse,
  FakeMessageJson,
  FakeSendOptions,
  FakeTruth,
  MyReactionState,
} from './fake-chat-server.js';
