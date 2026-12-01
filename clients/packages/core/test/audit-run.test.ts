import { describe, expect, it } from 'vitest';
import type { ChatApi } from '../src/api/client.js';
import { YankiApiError } from '../src/api/errors.js';
import type { OpsApi } from '../src/api/ops.js';
import type { ClientErrorReport } from '../src/api/types.js';
import { MemoryStorage, noopLogger } from '../src/index.js';
import type { StoredConversation } from '../src/index.js';
import type { SyncEngine } from '../src/sync/engine.js';
import { runLossAudit } from '../src/sync/auditRun.js';

function conversation(n: number): StoredConversation {
  return {
    id: `0190f5b4-0000-7000-8000-0000000000c${n.toString()}`,
    synced: true,
    type: 'group',
    role: 'member',
    lastSeq: 10n,
    lastRev: 0n,
    lastReadSeq: 10n,
    visibleFromSeq: 1n,
    membersRev: 1n,
    historyFrontier: 0n,
    seqWatermark: 10n,
    revWatermark: 0n,
    seqApplied: [],
    revApplied: [],
    membersStale: false,
  };
}

describe('loss audit run', () => {
  it("stops at the server's 429 instead of asking once per conversation", async () => {
    const storage = new MemoryStorage();
    await storage.open();
    let asked = 0;
    const reports: ClientErrorReport[] = [];
    const engine = {
      conversations: () => [conversation(1), conversation(2), conversation(3)],
    } as unknown as SyncEngine;
    const api = {
      auditDigest: () => {
        asked += 1;
        return Promise.reject(
          new YankiApiError({ reason: 'http', status: 429, message: 'Too Many Requests' }),
        );
      },
    } as unknown as ChatApi;
    const ops: OpsApi = {
      reportClientError: (report) => {
        reports.push(report);
        return Promise.resolve();
      },
    };
    const result = await runLossAudit({
      engine,
      api,
      ops,
      kv: storage.kv,
      timers: { setTimeout: () => 0, clearTimeout: () => undefined, now: () => 1_780_000_000_000 },
      logger: noopLogger,
      failedOperations: () => 0,
    });
    expect(asked).toBe(1);
    expect(result).toMatchObject({
      budgetExhausted: true,
      conversationsChecked: 0,
      reported: true,
    });
    expect(reports.map((r) => r.kind)).toEqual(['audit_completed']);
  });
});
