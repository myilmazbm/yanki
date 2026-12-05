import { YankiApiError } from '../api/errors.js';
import type { StoredAttachment } from '../storage/Storage.js';
import type { TimerHost } from '../time.js';
import { backoffDelayMs } from '../ws/backoff.js';
import type { UploadSource } from './files.js';
import type { AbortSignalLike, OpenFileRequest, UploadApi, UploadState } from './protocol.js';

/**
 * The resume loop of one upload (docs/protocol.md "Yükleme (T8)", docs/m4-plan.md exit line 2).
 *
 * - Parts go one at a time, in order; each carries its SHA-256 (`Content-Digest`).
 * - After any transient failure (no answer, `429`, `5xx`, `503 unavailable`) the client waits (1 s,
 *   ×2, at most 30 s, jitter) and reads the upload's state before it sends anything again: the
 *   server's `receivedParts` is the truth, so a part the server recorded is never sent again,
 *   whether the cut fell inside a part (its answer lost), between two parts or at the completion.
 * - A part answered `422 part_digest_mismatch` is sent again at once (at most twice more): its
 *   bytes were damaged on the way.
 * - The completion is repeatable and reads nothing: a lost answer is asked again; `409
 *   parts_missing` reads the state and sends what is missing.
 * - Permanent answers end the upload with a {@link TransferError} the UI can name; abort ends it
 *   with reason `aborted` and sends nothing more.
 */

/** Why an upload ended without a file (the UI's wording keys). */
export type TransferFailure =
  /** `410 upload_expired`: add the file again. */
  | 'expired'
  /** `422 file_type_blocked`. */
  | 'blocked'
  /** `422 limit_exceeded` and the file is above the node's limit. */
  | 'too-large'
  /** `422 limit_exceeded` below the limit: too many unsent uploads (100 or 4 GiB). */
  | 'too-many-unsent'
  /** `403`: the conversation is archived. */
  | 'forbidden'
  /** `404`: the upload or the conversation is gone (cancelled elsewhere, no longer a member). */
  | 'not-found'
  /** The transient failures did not stop within the attempts; retrying may help. */
  | 'network'
  /** The source could not be read (the file changed or went away). */
  | 'unreadable'
  /** Anything else the server refused (a bad request, an unknown code). */
  | 'rejected'
  /** Aborted locally (cancel, sign-out); nothing more was sent. */
  | 'aborted';

export class TransferError extends Error {
  override readonly name = 'TransferError';
  constructor(
    readonly reason: TransferFailure,
    cause?: unknown,
  ) {
    super(`the upload ended: ${reason}`, cause === undefined ? undefined : { cause });
  }
}

/** SHA-256 of a byte range. */
export type Sha256 = (bytes: Uint8Array<ArrayBuffer>) => Promise<Uint8Array>;

interface SubtleLike {
  digest(algorithm: string, data: Uint8Array<ArrayBuffer>): Promise<ArrayBuffer>;
}

/** {@link Sha256} of the platform's Web Crypto (browsers, WebView2, Node ≥ 20). */
export const webCryptoSha256: Sha256 = async (bytes) => {
  const subtle = (globalThis as { crypto?: { subtle?: SubtleLike } }).crypto?.subtle;
  if (subtle === undefined) throw new Error('No Web Crypto; pass FileSenderOptions.sha256.');
  return new Uint8Array(await subtle.digest('SHA-256', bytes));
};

export interface TransferOptions {
  api: UploadApi;
  timers: TimerHost;
  random: () => number;
  sha256: Sha256;
  signal?: AbortSignalLike;
  /** Transient failures in a row before the upload ends as `network`. Default 10 (~3.5 min). */
  maxAttempts?: number;
  /** The node's file limit, to tell `too-large` from `too-many-unsent`. */
  maxFileBytes: number;
  /** The upload was opened (its id is the attachment's). */
  onOpened?(uploadId: string): void;
  /** Bytes the server has recorded, after each part and each state read. */
  onProgress?(recordedBytes: number, totalBytes: number): void;
  /** Called for each part body put on the wire (tests count what was sent). */
  onPartSent?(part: number, bytes: number): void;
}

const BACKOFF = { initialMs: 1_000, maxMs: 30_000, factor: 2, jitter: 0.2 } as const;
const DIGEST_RETRIES = 2;

function failure(error: unknown, size: number, maxFileBytes: number): TransferError {
  if (error instanceof TransferError) return error;
  if (!(error instanceof YankiApiError)) return new TransferError('rejected', error);
  if (error.reason === 'transport' || error.transient) return new TransferError('network', error);
  const { status, code } = error;
  if (status === 410) return new TransferError('expired', error);
  if (status === 404) return new TransferError('not-found', error);
  if (status === 403) return new TransferError('forbidden', error);
  if (code === 'file_type_blocked') return new TransferError('blocked', error);
  if (code === 'limit_exceeded')
    return new TransferError(size > maxFileBytes ? 'too-large' : 'too-many-unsent', error);
  return new TransferError('rejected', error);
}

const transient = (error: unknown): error is YankiApiError =>
  error instanceof YankiApiError && error.transient;

/** Runs one upload to its completion; resolves with the file's attachment object. */
export class Transfer {
  private failures = 0;

  constructor(
    private readonly options: TransferOptions,
    private readonly source: UploadSource,
  ) {}

  private aborted(): void {
    if (this.options.signal?.aborted === true) throw new TransferError('aborted');
  }

  /** Waits the back-off of the failures in a row; ends as `network` once they are too many. */
  private async backOff(error: YankiApiError): Promise<void> {
    this.failures += 1;
    if (this.failures >= (this.options.maxAttempts ?? 10))
      throw new TransferError('network', error);
    const delay = Math.max(
      error.retryAfterMs ?? 0,
      backoffDelayMs(this.failures - 1, BACKOFF, this.options.random),
    );
    await new Promise<void>((resolve) => this.options.timers.setTimeout(resolve, delay));
    this.aborted();
  }

  /** `call`, again after each transient failure. */
  private async retrying<T>(call: () => Promise<T>): Promise<T> {
    for (;;) {
      this.aborted();
      try {
        const result = await call();
        this.failures = 0;
        return result;
      } catch (error) {
        this.aborted();
        if (!transient(error)) throw error;
        await this.backOff(error);
      }
    }
  }

  /**
   * Opens the file (or continues `uploadId`), sends the parts the server has not recorded and
   * completes it.
   */
  async run(request: OpenFileRequest, uploadId?: string): Promise<StoredAttachment> {
    const { api, signal } = this.options;
    try {
      let state: UploadState;
      if (uploadId === undefined) {
        // Not idempotent: a lost answer opens a second session; the first expires (T8).
        state = await this.retrying(() => api.open(request, signal));
        this.options.onOpened?.(state.id);
      } else {
        state = await this.retrying(() => api.state(uploadId, signal));
      }
      for (;;) {
        if (state.completed && state.attachment !== undefined) return state.attachment;
        state = await this.sendMissing(state);
        try {
          state = await this.retrying(() => api.complete(state.id, signal));
        } catch (error) {
          // Some part is not recorded after all: read the truth and send it.
          if (!(error instanceof YankiApiError && error.code === 'parts_missing')) throw error;
          state = await this.retrying(() => api.state(state.id, signal));
        }
      }
    } catch (error) {
      throw failure(error, request.size, this.options.maxFileBytes);
    }
  }

  /** Sends every part `receivedParts` does not list; after a transient failure, reads it again. */
  private async sendMissing(state: UploadState): Promise<UploadState> {
    const { api, signal, sha256 } = this.options;
    const size = state.size;
    const count = Math.ceil(size / state.partBytes);
    for (;;) {
      const received = new Set(state.receivedParts);
      this.progress(state, received);
      let next = 0;
      for (let n = 1; n <= count; n += 1) {
        if (!received.has(n)) {
          next = n;
          break;
        }
      }
      if (next === 0) return state;
      this.aborted();
      const start = (next - 1) * state.partBytes;
      const end = Math.min(size, start + state.partBytes);
      let bytes: Uint8Array<ArrayBuffer>;
      try {
        bytes = await this.source.read(start, end);
      } catch (cause) {
        throw new TransferError('unreadable', cause);
      }
      if (bytes.length !== end - start) throw new TransferError('unreadable');
      const digest = await sha256(bytes);
      try {
        for (let attempt = 0; ; attempt += 1) {
          this.aborted();
          this.options.onPartSent?.(next, bytes.length);
          try {
            await api.putPart(state.id, next, bytes, digest, signal);
            break;
          } catch (error) {
            const mismatch =
              error instanceof YankiApiError && error.code === 'part_digest_mismatch';
            if (!mismatch || attempt >= DIGEST_RETRIES) throw error;
          }
        }
        this.failures = 0;
        state = { ...state, receivedParts: [...state.receivedParts, next] };
      } catch (error) {
        this.aborted();
        if (!transient(error)) throw error;
        await this.backOff(error);
        // The server's record decides what goes next (the part may have arrived).
        state = await this.retrying(() => api.state(state.id, signal));
      }
    }
  }

  private progress(state: UploadState, received: ReadonlySet<number>): void {
    let bytes = 0;
    for (const n of received)
      bytes += Math.min(state.partBytes, state.size - (n - 1) * state.partBytes);
    this.options.onProgress?.(bytes, state.size);
  }

  /**
   * The thumbnail of `fileId` (T9): a second, single-part upload. Best effort for the caller: a
   * failure leaves the file without a preview. `409 conflict` (a thumbnail exists) is success.
   */
  async thumbnail(fileId: string, source: UploadSource, mediaType: string): Promise<void> {
    const { api, signal, sha256 } = this.options;
    const state = await this.retrying(() =>
      api.open({ previewOf: fileId, mediaType, size: source.size }, signal),
    );
    const bytes = await source.read(0, source.size);
    const digest = await sha256(bytes);
    await this.retrying(() => api.putPart(state.id, 1, bytes, digest, signal));
    try {
      await this.retrying(() => api.complete(state.id, signal));
    } catch (error) {
      if (!(error instanceof YankiApiError && error.status === 409 && error.code === 'conflict'))
        throw error;
    }
  }
}
