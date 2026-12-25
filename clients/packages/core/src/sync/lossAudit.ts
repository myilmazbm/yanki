/**
 * The loss audit, client side (docs/m3-plan.md T12, P17 (c), P18 (a); docs/protocol.md "Kayıp
 * denetimi özeti (T12)"): the digest formula (implemented here, checked against
 * `api/fixtures/audit/digest_vectors.json`) and the audit run's types. The run itself is
 * `ChatClient.runLossAudit`.
 */

/** One row of the digest input: a visible message in the range, `seq` ascending. */
export interface AuditDigestRow {
  seq: bigint;
  /** Canonical id: lowercase, hyphenated, 36 characters. */
  id: string;
  /** 0 for a message that never changed; a deleted message carries its deletion's rev. */
  rev: bigint;
}

/** The digest's input text: `"<seq>:<id>:<rev>\n"` per row, the last line ending with `\n` too. */
export function auditDigestText(rows: readonly AuditDigestRow[]): string {
  let text = '';
  for (const row of rows) text += `${row.seq.toString()}:${row.id}:${row.rev.toString()}\n`;
  return text;
}

/**
 * The digest of `rows` as the server computes it: SHA-256 of the UTF-8 text of
 * {@link auditDigestText}, lowercase hex. No rows: the digest of the empty input.
 */
export function auditDigest(rows: readonly AuditDigestRow[]): string {
  return sha256Hex(utf8(auditDigestText(rows)));
}

/** The client's daily budget of digest requests (the server's per-user budget is the binding one). */
export interface LossAuditBudget {
  /** Digest requests per UTC day on this device. */
  requestsPerDay: number;
}

/** Default {@link LossAuditBudget}: half of the server's example per-user budget (2,000 a day). */
export const DEFAULT_LOSS_AUDIT_BUDGET: Readonly<LossAuditBudget> = { requestsPerDay: 1_000 };

/** Options of one audit run. */
export interface LossAuditOptions {
  budget?: LossAuditBudget;
  /**
   * Aborts the run between conversations. An aborted run sends no completion report and keeps
   * none of its conversations as checked (the next run checks them again); the digest requests
   * it made still count against the day's budget. An `audit_mismatch` it already sent is not
   * taken back: when the difference remains, the next completed run reports it once more (the
   * server's error list may show it twice for one session-day), so that the completion report
   * that counts mismatches still counts it. A run that the node stops announcing during it ends
   * the same way.
   */
  signal?: { readonly aborted: boolean };
}

/**
 * The outcome of one run. A run on a node that did not announce the loss audit (the latest
 * `Welcome` of this client did not carry `limits.lossAuditEnabled`) does nothing: `disabled` is
 * `true` and every count is 0. A run during which a new `Welcome` stopped announcing it ends
 * between two conversations like an aborted one: `disabled` is `true`, nothing is reported, and
 * its counts are what it did before. Otherwise the conversations changed since the last completed run were compared
 * where the client had caught up and was not ahead of the answer (`W ≥ B'`, no open hole in
 * `[A, B']`, `Wr ≥ R`, no held `rev > R`), each mismatch re-checked once after the usual fill. The counts are what the completion report carries
 * (`kind: 'audit_completed'`); each lasting mismatch was reported as `audit_mismatch`.
 */
export interface LossAuditResult {
  conversationsChecked: number;
  mismatches: number;
  /**
   * Entries of the queue in permanent failure when the run ended: the failed sends (a failed
   * edit, delete or reaction leaves the queue, T14 rule 5).
   */
  failedOperations: number;
  /** Digest requests made in this run. */
  requests: number;
  /**
   * `true` when a budget stopped the run before every changed conversation was checked: this
   * device's day budget, or the server's (`429`).
   */
  budgetExhausted: boolean;
  /**
   * Set when the server refused a digest request (`429`): run no audit again sooner than this many
   * milliseconds after the run (what the answer named, an hour when it named nothing).
   */
  retryAfterMs?: number | undefined;
  /**
   * `true` when the completion report reached the server. A run sends none while a conversation is
   * undecided, in it or since an earlier run: a difference whose second check or `/sync` could not
   * be made, or a client ahead of every answer. Run it again, with a growing pause.
   */
  reported: boolean;
  /**
   * `true` when the node did not announce the loss audit, or stopped announcing it during the run:
   * nothing (more) was asked and nothing reported (docs/protocol.md "Kayıp denetimi özeti (T12)",
   * the announcement).
   */
  disabled: boolean;
}

// ---- SHA-256 (FIPS 180-4) without a platform API: the core has neither WebCrypto nor Node. ----

const K = new Uint32Array([
  0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
  0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
  0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
  0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
  0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
  0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
  0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
  0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
]);

function utf8(text: string): Uint8Array {
  const bytes: number[] = [];
  for (const char of text) {
    const code = char.codePointAt(0) ?? 0;
    if (code < 0x80) bytes.push(code);
    else if (code < 0x800) bytes.push(0xc0 | (code >> 6), 0x80 | (code & 0x3f));
    else if (code < 0x10000) {
      bytes.push(0xe0 | (code >> 12), 0x80 | ((code >> 6) & 0x3f), 0x80 | (code & 0x3f));
    } else {
      bytes.push(
        0xf0 | (code >> 18),
        0x80 | ((code >> 12) & 0x3f),
        0x80 | ((code >> 6) & 0x3f),
        0x80 | (code & 0x3f),
      );
    }
  }
  return Uint8Array.from(bytes);
}

function sha256Hex(data: Uint8Array): string {
  const h = new Uint32Array([
    0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
  ]);
  const blocks = Math.ceil((data.length + 9) / 64);
  const padded = new Uint8Array(blocks * 64);
  padded.set(data);
  padded[data.length] = 0x80;
  const view = new DataView(padded.buffer);
  const bits = data.length * 8;
  view.setUint32(padded.length - 8, Math.floor(bits / 0x1_0000_0000));
  view.setUint32(padded.length - 4, bits >>> 0);
  const w = new Uint32Array(64);
  for (let block = 0; block < blocks; block += 1) {
    for (let t = 0; t < 16; t += 1) w[t] = view.getUint32(block * 64 + t * 4);
    for (let t = 16; t < 64; t += 1) {
      const x = w[t - 15] ?? 0;
      const y = w[t - 2] ?? 0;
      const s0 = rotr(x, 7) ^ rotr(x, 18) ^ (x >>> 3);
      const s1 = rotr(y, 17) ^ rotr(y, 19) ^ (y >>> 10);
      w[t] = ((w[t - 16] ?? 0) + s0 + (w[t - 7] ?? 0) + s1) >>> 0;
    }
    let a = h[0] ?? 0;
    let b = h[1] ?? 0;
    let c = h[2] ?? 0;
    let d = h[3] ?? 0;
    let e = h[4] ?? 0;
    let f = h[5] ?? 0;
    let g = h[6] ?? 0;
    let hh = h[7] ?? 0;
    for (let t = 0; t < 64; t += 1) {
      const t1 =
        (hh +
          (rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25)) +
          ((e & f) ^ (~e & g)) +
          (K[t] ?? 0) +
          (w[t] ?? 0)) >>>
        0;
      const t2 = ((rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22)) + ((a & b) ^ (a & c) ^ (b & c))) >>> 0;
      hh = g;
      g = f;
      f = e;
      e = (d + t1) >>> 0;
      d = c;
      c = b;
      b = a;
      a = (t1 + t2) >>> 0;
    }
    h[0] = ((h[0] ?? 0) + a) >>> 0;
    h[1] = ((h[1] ?? 0) + b) >>> 0;
    h[2] = ((h[2] ?? 0) + c) >>> 0;
    h[3] = ((h[3] ?? 0) + d) >>> 0;
    h[4] = ((h[4] ?? 0) + e) >>> 0;
    h[5] = ((h[5] ?? 0) + f) >>> 0;
    h[6] = ((h[6] ?? 0) + g) >>> 0;
    h[7] = ((h[7] ?? 0) + hh) >>> 0;
  }
  let hex = '';
  for (const word of h) hex += word.toString(16).padStart(8, '0');
  return hex;
}

function rotr(value: number, shift: number): number {
  return (value >>> shift) | (value << (32 - shift));
}
