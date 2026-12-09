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
 *   The failures in a row are counted until a part or the completion succeeds: a state read in
 *   between does not reset them (the state answers from SQL while the share may be down).
 * - `503 unavailable` is the server saying "wait" (the file share is out of reach, docs/protocol.md
 *   "Dosya hata kodları"): it does not count toward the attempts, so the upload keeps waiting for as
 *   long as the server says so and goes on by itself when it takes files again; the wait starts at
 *   about 1 s, doubles to the cap (30 s, each with its spread) and stays there, and starts short
 *   again after progress ("Pay beklerken"). It
 *   proves the request was answered, not lost, so the lost connections counted before it were not in
 *   a row: it sets their count back to zero. **While the server says it cannot take files, no file
 *   bytes go**: after a `503 unavailable` on a part or the completion the upload waits by reading its
 *   state (one small request per waiting upload per back-off interval) and sends again only once the
 *   state no longer carries `unavailable` ("Yükleme (T8)"). A state read that says so at a resume (a
 *   reload, the person's retry, after a lost connection) waits the same way before any part. A part
 *   that a "yes" let go and that gets `503 unavailable` again (two nodes that disagree for a moment, a
 *   flapping share) is a flap: before the part goes again the upload asks at least 2, 4, 8, at most
 *   16 questions, counted whatever they answer, and sends on the first "yes" after them, so a "yes"
 *   after a long outage sends at once. Flaps count until a part or the completion goes through; no
 *   other failure counts as one. The completion carries no body: it goes again on the first "yes"
 *   and is never a flap. An older server never writes the flag: every "yes" is then a flap, and the
 *   same doubling bounds what it costs. What ends such a wait besides the server
 *   coming back: the abort (at once, also in the middle of a wait), the level, and every answer that
 *   is not `503 unavailable`: the server's expiry is `410` (a part or the open session 24 hours after
 *   the open; once the completion has begun, the attachment row written, 7 days after that), a cancel
 *   elsewhere `404`. {@link TransferOptions.unavailableUsesAttempts} opts out (the thumbnail).
 * - Every call first asks {@link TransferOptions.allowed} (the effective feature level, "Düzey 4
 *   (T14)"): below it the upload stops as `network`, its session kept for a retry.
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
  /**
   * Transient failures in a row before the upload ends as `network`. Default 10 (~2.5 min). A `503
   * unavailable` does not count: the server is answering, and asks the client to wait.
   */
  maxAttempts?: number;
  /**
   * A `503 unavailable` uses up an attempt like any other transient failure, so the transfer ends
   * within {@link maxAttempts} during an outage too. Default `false`; the thumbnail, best effort,
   * sets it.
   */
  unavailableUsesAttempts?: boolean;
  /** The node's file limit, to tell `too-large` from `too-many-unsent`. */
  maxFileBytes: number;
  /** The upload was opened (its id is the attachment's). */
  onOpened?(uploadId: string): void;
  /** Bytes the server has recorded, after each part and each state read. */
  onProgress?(recordedBytes: number, totalBytes: number): void;
  /**
   * The upload is waiting because the server answered `503 unavailable` (on the upload routes: the
   * file share cannot be reached; docs/protocol.md) and retries by itself, for as long as the
   * server answers so (`true`), or no longer (`false`: a part or the completion went through, or the
   * last failure was another one, such as a lost connection). Called on changes only.
   */
  onServerUnavailable?(unavailable: boolean): void;
  /** Called for each part body put on the wire (tests count what was sent). */
  onPartSent?(part: number, bytes: number): void;
  /**
   * Whether the upload routes may be called now (the latest `Welcome` announced level 4 or more);
   * asked before every call. Default: always.
   */
  allowed?(): boolean;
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

/** The server asks the client to wait (`503 unavailable`; on the upload routes: the share). */
const asksToWait = (error: YankiApiError): boolean =>
  error.status === 503 && error.code === 'unavailable';

/** The platform's `AbortSignal` (the sender's), seen through {@link AbortSignalLike}. */
interface AbortEvents {
  addEventListener?(type: 'abort', listener: () => void): void;
  removeEventListener?(type: 'abort', listener: () => void): void;
}

/** Runs one upload to its completion; resolves with the file's attachment object. */
export class Transfer {
  /** Failures in a row that use up the attempts (not `503 unavailable`: it ends the row). */
  private failures = 0;
  /** Waits in a row (every transient failure): the back-off's step. */
  private waits = 0;
  private unavailable = false;
  /** Parts a "yes" let go that got `503 unavailable` again, since the last progress (at most 4). */
  private flaps = 0;

  constructor(
    private readonly options: TransferOptions,
    private readonly source: UploadSource,
  ) {}

  private aborted(): void {
    if (this.options.signal?.aborted === true) throw new TransferError('aborted');
  }

  /** Before a call: not aborted, and the level still allows the upload routes. */
  private mayCall(): void {
    this.aborted();
    if (this.options.allowed?.() === false) throw new TransferError('network');
  }

  /** Whether the upload waits on the server's `503 unavailable` ({@link TransferOptions.onServerUnavailable}). */
  private waitsOnServer(unavailable: boolean): void {
    if (unavailable === this.unavailable) return;
    this.unavailable = unavailable;
    this.options.onServerUnavailable?.(unavailable);
  }

  /** A part or the completion went through: the failures in a row end. */
  private moved(): void {
    this.failures = 0;
    this.waits = 0;
    this.flaps = 0;
    this.waitsOnServer(false);
  }

  /**
   * After `503 unavailable` (`cause`) on a part or the completion of upload `id`, or a state read
   * that said so: waits and reads the state, again and again, until it no longer says
   * `unavailable` and at least `needed` questions were asked (whatever they answered: the flaps'
   * bound, not "yes" answers in a row). Sends nothing but state reads.
   */
  private async untilServerTakes(
    id: string,
    cause?: YankiApiError,
    needed = 2 ** this.flaps,
  ): Promise<UploadState> {
    for (let asked = 1; ; asked++) {
      await this.backOff(cause);
      const state = await this.retrying(
        () => this.options.api.state(id, this.options.signal),
        false,
      );
      if (state.completed || (state.unavailable !== true && asked >= needed)) return state;
    }
  }

  /** The completion; after `503 unavailable` it waits on the state ({@link retrying}). */
  private complete(id: string): Promise<UploadState> {
    return this.retrying(() => this.options.api.complete(id, this.options.signal), true, id);
  }

  /**
   * Waits the back-off of the failures in a row; ends as `network` once those that count are too
   * many. `503 unavailable` does not count: the wait doubles up to the cap and stays there while the
   * server says so (a part or the completion that goes through starts it short again, {@link moved}).
   * No `error`: a state read said `unavailable`, which stands for that `503`.
   */
  private async backOff(error?: YankiApiError): Promise<void> {
    const wait = error === undefined || asksToWait(error);
    this.waitsOnServer(wait);
    if (wait && this.options.unavailableUsesAttempts !== true) {
      // Answered: the connection works, so the losses before this answer were not in a row.
      this.failures = 0;
    } else {
      this.failures += 1;
      if (this.failures >= (this.options.maxAttempts ?? 10))
        throw new TransferError('network', error);
    }
    // The step stops growing at the cap (2^5 s > 30 s).
    this.waits = Math.min(this.waits + 1, 6);
    const delay = Math.max(
      error?.retryAfterMs ?? 0,
      backoffDelayMs(this.waits - 1, BACKOFF, this.options.random),
    );
    await this.sleep(delay);
    this.aborted();
  }

  /** `ms` on the timers; an abort ends it at once (when the signal can say so). */
  private sleep(ms: number): Promise<void> {
    const { timers } = this.options;
    const signal = this.options.signal as (AbortSignalLike & AbortEvents) | undefined;
    if (signal?.aborted === true) return Promise.resolve();
    return new Promise<void>((resolve) => {
      const done = (): void => {
        timers.clearTimeout(handle);
        signal?.removeEventListener?.('abort', done);
        resolve();
      };
      const handle = timers.setTimeout(done, ms);
      signal?.addEventListener?.('abort', done);
    });
  }

  /**
   * `call`, again after each transient failure. `progress`: its success proves the upload moves on
   * and resets the failures in a row (a part, the completion, the open); a state read does not.
   * `waitOn` (the completion of that upload): after `503 unavailable` the call waits on the state
   * ({@link untilServerTakes}) instead of going again; a state that says completed is the answer.
   */
  private async retrying<T>(call: () => Promise<T>, progress = true, waitOn?: string): Promise<T> {
    for (;;) {
      this.mayCall();
      try {
        const result = await call();
        if (progress) this.moved();
        return result;
      } catch (error) {
        this.aborted();
        if (!transient(error)) throw error;
        if (waitOn !== undefined && asksToWait(error)) {
          // No body to save: the first "yes" lets it go, and its 503 is no flap.
          const state = await this.untilServerTakes(waitOn, error, 1);
          if (state.completed) {
            this.moved();
            return state as T;
          }
          continue;
        }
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
        state = await this.retrying(() => api.state(uploadId, signal), false);
      }
      for (;;) {
        if (state.completed && state.attachment !== undefined) return state.attachment;
        state = await this.sendMissing(state);
        try {
          state = await this.complete(state.id);
        } catch (error) {
          // Some part is not recorded after all: read the truth and send it.
          if (!(error instanceof YankiApiError && error.code === 'parts_missing')) throw error;
          state = await this.retrying(() => api.state(state.id, signal), false);
        }
      }
    } catch (error) {
      throw failure(error, request.size, this.options.maxFileBytes);
    }
  }

  /** Sends every part `receivedParts` does not list; after a transient failure, reads it again. */
  private async sendMissing(state: UploadState, source = this.source): Promise<UploadState> {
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
      if (state.unavailable === true) {
        // A resume or a state read after a lost connection: the server cannot take the part now.
        state = await this.untilServerTakes(state.id);
        continue;
      }
      this.mayCall();
      const start = (next - 1) * state.partBytes;
      const end = Math.min(size, start + state.partBytes);
      let bytes: Uint8Array<ArrayBuffer>;
      try {
        bytes = await source.read(start, end);
      } catch (cause) {
        throw new TransferError('unreadable', cause);
      }
      if (bytes.length !== end - start) throw new TransferError('unreadable');
      const digest = await sha256(bytes);
      try {
        for (let attempt = 0; ; attempt += 1) {
          this.mayCall();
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
        this.moved();
        state = { ...state, receivedParts: [...state.receivedParts, next] };
      } catch (error) {
        if (error instanceof TransferError) throw error;
        this.aborted();
        if (!transient(error)) throw error;
        if (asksToWait(error)) {
          // The server said "wait": no part goes until its state says it takes files again (the
          // answer also says whether the part was recorded meanwhile). A send after a wait went on a
          // "yes" of the state (only a state read without "unavailable" lets a part go): its 503 is
          // a flap. The first 503 since the last progress is not.
          if (this.waits > 0) this.flaps = Math.min(this.flaps + 1, 4);
          state = await this.untilServerTakes(state.id, error);
          continue;
        }
        await this.backOff(error);
        // The answer may be lost: the server's record decides what goes next (the part may have
        // arrived). Its success is no progress: only a part or the completion resets the
        // failures in a row.
        state = await this.retrying(() => api.state(state.id, signal), false);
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
   * `onOpened` gets the thumbnail's own upload id (it counts against the unsent-upload limit
   * until its file is bound, so the caller cancels it with its file).
   */
  async thumbnail(fileId: string, source: UploadSource, mediaType: string): Promise<void> {
    const { api, signal } = this.options;
    let state = await this.retrying(() =>
      api.open({ previewOf: fileId, mediaType, size: source.size }, signal),
    );
    this.options.onOpened?.(state.id);
    // The same part loop as a file's: no body goes while the server says it cannot take files.
    state = await this.sendMissing(state, source);
    if (state.completed) return;
    try {
      await this.complete(state.id);
    } catch (error) {
      if (!(error instanceof YankiApiError && error.status === 409 && error.code === 'conflict'))
        throw error;
    }
  }
}
