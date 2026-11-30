/**
 * Feature levels (docs/protocol.md "Duyuru ve sürüm uyumu (T8)", docs/m3-plan.md P1). A node
 * announces its level in `Welcome.featureLevel` (absent = 0, an M2 node).
 */

/** The level that carries M3: edits, reactions, threads, mentions, teams and every M3 endpoint. */
export const FEATURE_LEVEL_M3 = 3;

/**
 * The level this client implements. It stays 2 until `m3-client-engine` implements the M3 client
 * rules and raises it in one place; the client flow runner gates M3 flows on it
 * (`clientFlowGate` of `@yanki/test-utils`). M3 requests are sent, and M3 endpoints called, only
 * while the latest `Welcome` announced at least {@link FEATURE_LEVEL_M3}.
 */
export const CLIENT_FEATURE_LEVEL = 2;
