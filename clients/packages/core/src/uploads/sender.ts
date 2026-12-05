import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import { noopLogger } from '../logger.js';
import { MAX_ATTACHMENTS } from '../outbox/validate.js';
import type { KvStore, StoredAttachment } from '../storage/Storage.js';
import type { ChatClient } from '../sync/chat.js';
import { FEATURE_LEVEL_M4 } from '../sync/featureLevel.js';
import type { TimerHost } from '../time.js';
import { systemTimerHost } from '../time.js';
import { FileInputError, fileRequest } from './files.js';
import type { FileInput } from './files.js';
import { createUploadApi } from './protocol.js';
import type { AbortControllerLike, OpenFileRequest, UploadApi, UploadFetch } from './protocol.js';
import { Transfer, TransferError, webCryptoSha256 } from './transfer.js';
import type { Sha256, TransferFailure } from './transfer.js';

/**
 * One selection is one message (docs/m4-plan.md T12): the files a user picked, dropped or pasted
 * at once, at most ten, with the composer's text as the caption. Every file uploads on its own
 * (resuming from network cuts); the message enters the send queue only once every file of the
 * set has completed, so it never holds the conversation's send order while it uploads. A cancelled
 * file leaves the set; a failed one keeps the set with retry and remove. Uploads in flight count as
 * pending work for the sign-out warning and the tab take-over (`ChatClient.addPendingWork`). A
 * reload cannot resume a set (T12): the next page finds it in the key/value area, cancels its
 * uploads on the server and reports it through {@link FileSender.interrupted} ("the upload was
 * cancelled, add the file again").
 */

/** The state of one file of a set. */
export type FileState = 'uploading' | 'done' | 'failed';

export interface FileView {
  /** Stable key of the file within its set. */
  key: string;
  /** The name as it will be sent (shortened, cleaned). */
  name: string;
  size: number;
  mediaType: string;
  state: FileState;
  /** Bytes the server has recorded (per part). */
  recordedBytes: number;
  /** Why it failed (`state: 'failed'`). */
  failure?: TransferFailure;
}

export interface FileSetView {
  id: string;
  conversationId: string;
  caption: string;
  files: readonly FileView[];
}

/** A set a previous page left unfinished (a reload, a crash): its uploads were cancelled. */
export interface InterruptedSet {
  conversationId: string;
  /** The names of its files, to say which ones to add again. */
  names: readonly string[];
}

export interface FileSenderEvents extends Record<string, unknown[]> {
  /** A set or a file of one changed (progress included). */
  changed: [];
  /** Every file of a set completed and its message is queued (`clientMsgId`); the set is gone. */
  queued: [setId: string, clientMsgId: string];
}

export interface FileSenderOptions {
  /** The node's origin (as `ChatClientOptions.baseUrl`). */
  baseUrl: string;
  /** The binary HTTP seam with an abort signal. */
  fetch: UploadFetch;
  getToken?: () => Promise<string>;
  credentials?: 'include' | 'omit';
  /** Where unfinished sets are remembered across a reload (the chat store's `kv`). */
  kv: KvStore;
  timers?: TimerHost;
  random?: () => number;
  logger?: Logger;
  /** SHA-256 of a part; default Web Crypto. */
  sha256?: Sha256;
  /** Makes an abort controller; default the platform's `AbortController`. */
  abortController?: () => AbortControllerLike;
  /** Transient failures in a row before a file fails as `network`. */
  maxAttempts?: number;
  /** For tests: an {@link UploadApi} instead of the one built from `fetch`. */
  api?: UploadApi;
}

export interface FileSender extends EventSubscriber<FileSenderEvents> {
  /**
   * Start a set: validates every file against the contract's bounds and the node's limit before
   * anything is opened (throws {@link FileInputError}), then uploads them. Feature level 4 only.
   */
  select(conversationId: string, files: readonly FileInput[], caption?: string): string;
  /** The sets in progress (uploading, or holding a failed file), oldest first. */
  sets(): FileSetView[];
  /** Replace a set's caption (the composer's text) before it is queued. */
  setCaption(setId: string, caption: string): void;
  /** Cancel one file: it leaves the set and its upload is removed on the server. */
  cancelFile(setId: string, key: string): void;
  /** Upload a failed file again (resuming where the server's record allows). */
  retryFile(setId: string, key: string): void;
  /** Cancel every file of a set; the set is gone. */
  cancelSet(setId: string): void;
  /** An upload is in flight or a set waits for a retry. */
  hasPending(): boolean;
  /** What a previous page left unfinished (read when the sender was created). */
  interrupted(): Promise<readonly InterruptedSet[]>;
  /**
   * Stop (sign-out, tab take-over, page leaving): every transfer is aborted. `cancel: true` also
   * removes the uploads on the server (best effort) and forgets the sets.
   */
  dispose(options?: { cancel?: boolean }): Promise<void>;
}

/** The key/value entry of unfinished sets (names and upload ids; never sent anywhere). */
export const UPLOADS_KEY = 'yanki.uploads.v1';

interface FileRecord extends FileView {
  input: FileInput;
  request: OpenFileRequest;
  uploadId?: string;
  attachment?: StoredAttachment;
  controller?: AbortControllerLike;
}

interface SetRecord {
  id: string;
  conversationId: string;
  caption: string;
  files: FileRecord[];
  /** The message is being queued: no second send, no more changes. */
  queuing?: boolean;
}

type Remembered = { c: string; f: { n: string; u?: string }[] }[];

function defaultAbortController(): AbortControllerLike {
  const ctor = (globalThis as { AbortController?: new () => AbortControllerLike }).AbortController;
  if (ctor === undefined)
    throw new Error('No AbortController; pass FileSenderOptions.abortController.');
  return new ctor();
}

/** Creates the {@link FileSender} of a chat client. */
export function createFileSender(chat: ChatClient, options: FileSenderOptions): FileSender {
  const timers = options.timers ?? systemTimerHost;
  const random = options.random ?? ((): number => Math.random());
  const logger = options.logger ?? noopLogger;
  const sha256 = options.sha256 ?? webCryptoSha256;
  const newController = options.abortController ?? defaultAbortController;
  const api =
    options.api ??
    createUploadApi({
      baseUrl: options.baseUrl,
      fetch: options.fetch,
      ...(options.getToken === undefined ? {} : { getToken: options.getToken }),
      ...(options.credentials === undefined ? {} : { credentials: options.credentials }),
    });
  const emitter = createEmitter<FileSenderEvents>();
  const sets = new Map<string, SetRecord>();
  let nextId = 1;
  let disposed = false;

  const changed = (): void => {
    for (const cause of emitter.emit('changed'))
      logger.error('a file sender listener threw', { cause });
  };

  /** Remember the unfinished sets (names and upload ids) for the next page. */
  let saving: Promise<void> = Promise.resolve();
  function remember(): void {
    const value: Remembered = [...sets.values()].map((set) => ({
      c: set.conversationId,
      f: set.files.map((f) =>
        f.uploadId === undefined ? { n: f.name } : { n: f.name, u: f.uploadId },
      ),
    }));
    saving = saving
      .then(() =>
        value.length === 0
          ? options.kv.delete(UPLOADS_KEY)
          : options.kv.set(UPLOADS_KEY, JSON.stringify(value)),
      )
      .catch((error: unknown) => {
        logger.debug('unfinished uploads not remembered', { error });
      });
  }

  // What a previous page left: cancelled on the server, reported once.
  const left: Promise<InterruptedSet[]> = options.kv
    .get(UPLOADS_KEY)
    .then(async (text) => {
      if (text === undefined) return [];
      await options.kv.delete(UPLOADS_KEY);
      const value = JSON.parse(text) as Remembered;
      for (const set of value)
        for (const file of set.f)
          if (file.u !== undefined) api.cancel(file.u).catch(() => undefined);
      return value.map((set) => ({ conversationId: set.c, names: set.f.map((f) => f.n) }));
    })
    .catch((error: unknown) => {
      logger.debug('unfinished uploads not read', { error });
      return [];
    });

  const unregister = chat.addPendingWork(() => !disposed && sets.size > 0);

  function find(setId: string, key: string): { set: SetRecord; file: FileRecord } | undefined {
    const set = sets.get(setId);
    const file = set?.files.find((f) => f.key === key);
    return set === undefined || file === undefined ? undefined : { set, file };
  }

  function start(set: SetRecord, file: FileRecord): void {
    const controller = newController();
    file.controller = controller;
    file.state = 'uploading';
    delete file.failure;
    const transfer = new Transfer(
      {
        api,
        timers,
        random,
        sha256,
        signal: controller.signal,
        maxFileBytes: chat.store.getState().limits.maxFileBytes,
        ...(options.maxAttempts === undefined ? {} : { maxAttempts: options.maxAttempts }),
        onOpened: (id) => {
          file.uploadId = id;
          remember();
          const thumbnail = file.input.thumbnail;
          if (thumbnail !== undefined) {
            new Transfer(
              {
                api,
                timers,
                random,
                sha256,
                signal: controller.signal,
                maxFileBytes: 0,
                maxAttempts: 3,
              },
              thumbnail.source,
            )
              .thumbnail(id, thumbnail.source, thumbnail.mediaType)
              .catch((error: unknown) => {
                logger.info('a thumbnail was not uploaded', {
                  reason: error instanceof TransferError ? error.reason : 'error',
                });
              });
          }
        },
        onProgress: (bytes) => {
          if (file.recordedBytes === bytes) return;
          file.recordedBytes = bytes;
          changed();
        },
      },
      file.input.source,
    );
    transfer
      .run(file.request, file.uploadId)
      .then((attachment) => {
        if (file.controller !== controller) return;
        file.state = 'done';
        file.attachment = attachment;
        file.recordedBytes = file.size;
        changed();
        void queueIfDone(set);
      })
      .catch((error: unknown) => {
        if (file.controller !== controller || controller.signal.aborted) return;
        const reason = error instanceof TransferError ? error.reason : 'rejected';
        logger.info('an upload failed', { reason });
        file.state = 'failed';
        file.failure = reason;
        // A session that cannot continue is opened afresh by a retry.
        if (reason !== 'network') delete file.uploadId;
        remember();
        changed();
      });
  }

  /**
   * Every file is done: queue the message (T12), then forget the set. The set stays (and counts as
   * pending) until the queued send is durable, so no moment exists where neither holds the work.
   */
  async function queueIfDone(set: SetRecord): Promise<void> {
    if (sets.get(set.id) !== set || set.queuing === true || set.files.length === 0) return;
    if (!set.files.every((f) => f.state === 'done')) return;
    set.queuing = true;
    let clientMsgId: string | undefined;
    try {
      clientMsgId = await chat.send(set.conversationId, set.caption, '', {
        attachments: set.files.flatMap((f) => (f.attachment === undefined ? [] : [f.attachment])),
      });
    } catch (error) {
      // The caption was checked at select; a storage failure leaves the files completed and
      // unbound (they expire after seven days, T8).
      logger.warn('a file message was not queued', { error });
    }
    sets.delete(set.id);
    remember();
    if (clientMsgId !== undefined)
      for (const cause of emitter.emit('queued', set.id, clientMsgId))
        logger.error('a file sender listener threw', { cause });
    changed();
  }

  function drop(file: FileRecord): void {
    file.controller?.abort();
    delete file.controller;
    if (file.uploadId !== undefined) api.cancel(file.uploadId).catch(() => undefined);
  }

  return {
    on: (event, listener) => emitter.on(event, listener),
    once: (event, listener) => emitter.once(event, listener),
    off: (event, listener) => {
      emitter.off(event, listener);
    },
    listenerCount: (event) => emitter.listenerCount(event),

    select(conversationId, files, caption = '') {
      const state = chat.store.getState();
      if (state.featureLevel < FEATURE_LEVEL_M4) throw new FileInputError('feature-level');
      if (files.length === 0) throw new FileInputError('no-files');
      if (files.length > MAX_ATTACHMENTS) throw new FileInputError('too-many-files');
      if (caption.length > state.limits.maxBodyLength) throw new FileInputError('caption-too-long');
      const cid = conversationId.toLowerCase();
      // Every file is checked before anything is opened.
      const checked = files.map((input, index) => ({
        input,
        request: fileRequest(cid, input, state.limits.maxFileBytes, index),
      }));
      const set: SetRecord = {
        id: `set-${(nextId++).toString()}`,
        conversationId: cid,
        caption,
        files: checked.map(({ input, request }, index) => {
          return {
            key: index.toString(),
            name: request.name,
            size: request.size,
            mediaType: request.mediaType,
            state: 'uploading',
            recordedBytes: 0,
            input,
            request,
          };
        }),
      };
      sets.set(set.id, set);
      remember();
      for (const file of set.files) start(set, file);
      changed();
      return set.id;
    },

    sets: () =>
      [...sets.values()].map((set) => ({
        id: set.id,
        conversationId: set.conversationId,
        caption: set.caption,
        files: set.files.map((f) => {
          const view: FileView = {
            key: f.key,
            name: f.name,
            size: f.size,
            mediaType: f.mediaType,
            state: f.state,
            recordedBytes: f.recordedBytes,
          };
          if (f.failure !== undefined) view.failure = f.failure;
          return view;
        }),
      })),

    setCaption(setId, caption) {
      const set = sets.get(setId);
      if (set !== undefined) set.caption = caption;
    },

    cancelFile(setId, key) {
      const found = find(setId, key);
      if (found === undefined || found.set.queuing === true) return;
      drop(found.file);
      found.set.files = found.set.files.filter((f) => f !== found.file);
      if (found.set.files.length === 0) sets.delete(setId);
      remember();
      changed();
      void queueIfDone(found.set);
    },

    retryFile(setId, key) {
      const found = find(setId, key);
      if (found?.file.state !== 'failed') return;
      start(found.set, found.file);
      changed();
    },

    cancelSet(setId) {
      const set = sets.get(setId);
      if (set === undefined || set.queuing === true) return;
      for (const file of set.files) drop(file);
      sets.delete(setId);
      remember();
      changed();
    },

    hasPending: () => !disposed && sets.size > 0,

    interrupted: () => left,

    async dispose(disposeOptions = {}) {
      disposed = true;
      unregister();
      for (const set of sets.values())
        for (const file of set.files) {
          if (disposeOptions.cancel === true) drop(file);
          else file.controller?.abort();
        }
      if (disposeOptions.cancel === true) {
        sets.clear();
        remember();
      }
      await saving;
    },
  };
}
