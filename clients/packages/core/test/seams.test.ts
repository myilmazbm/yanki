import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { auditDigest, auditDigestText, foldName } from '../src/index.js';
import type { AuditDigestRow } from '../src/index.js';

/**
 * The two pure helpers of the M3 seams that have one home in the core: the loss audit digest
 * (shared vectors with the server and both flow runners) and the directory's name folding (the
 * server's `NameFolding` cases).
 */

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..', '..', '..');

interface VectorCase {
  name: string;
  rows: { seq: string; id: string; rev: string }[];
  text: string;
  digest: string;
}

const vectors = (
  JSON.parse(
    readFileSync(join(root, 'api', 'fixtures', 'audit', 'digest_vectors.json'), 'utf8'),
  ) as { cases: VectorCase[] }
).cases;

describe('loss audit digest', () => {
  it.each(vectors.map((v) => [v.name, v] as const))('matches the shared vector: %s', (_, v) => {
    const rows: AuditDigestRow[] = v.rows.map((r) => ({
      seq: BigInt(r.seq),
      id: r.id,
      rev: BigInt(r.rev),
    }));
    expect(auditDigestText(rows)).toBe(v.text);
    expect(auditDigest(rows)).toBe(v.digest);
  });

  it('agrees with SHA-256 across block boundaries (a full 1,000-row request)', () => {
    const rows: AuditDigestRow[] = [];
    for (let seq = 1n; seq <= 1_000n; seq += 1n) {
      const tail = seq.toString(16).padStart(12, '0');
      rows.push({
        seq,
        id: `0190f0a1-0000-7000-8000-${tail}`,
        rev: seq % 7n === 0n ? seq * 3n : 0n,
      });
      const text = auditDigestText(rows);
      if (rows.length <= 70 || rows.length % 97 === 0 || rows.length === 1_000) {
        expect(auditDigest(rows)).toBe(createHash('sha256').update(text, 'utf8').digest('hex'));
      }
    }
  });
});

describe('name folding', () => {
  it.each([
    ['Çağla', 'cagla'],
    ['ÇAĞL', 'cagl'],
    ['İstanbul', 'istanbul'],
    ['ISPARTA', 'isparta'],
    ['ılık şüphe ÖĞÜŞ', 'ilik suphe ogus'],
    ['i̇', 'i'],
    ['ı̇', 'i̇'],
    ['ΟΔΟΣ', 'οδοσ'],
  ])('folds %s', (text, folded) => {
    expect(foldName(text)).toBe(folded);
  });
});
