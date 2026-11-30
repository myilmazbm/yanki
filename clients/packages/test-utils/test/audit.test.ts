import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { auditDigest, auditDigestText, findFixturesRoot } from '../src/index.js';
import type { AuditRow } from '../src/index.js';

/**
 * The shared vectors of the loss-audit digest (api/fixtures/audit/digest_vectors.json); the C#
 * twin is AuditDigestVectorTests.
 */
interface VectorFile {
  cases: { name: string; rows: AuditRow[]; text: string; digest: string }[];
}

const root = findFixturesRoot();
const vectors = JSON.parse(
  readFileSync(join(root ?? '', 'audit', 'digest_vectors.json'), 'utf8'),
) as VectorFile;

describe('loss-audit digest vectors', () => {
  it('has cases', () => {
    expect(vectors.cases.length).toBeGreaterThanOrEqual(3);
  });
  for (const vector of vectors.cases) {
    it(vector.name, () => {
      expect(auditDigestText(vector.rows)).toBe(vector.text);
      expect(auditDigest(vector.rows)).toBe(vector.digest);
    });
  }
});
