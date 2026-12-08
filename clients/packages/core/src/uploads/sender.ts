import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import { noopLogger } from '../logger.js';
import type { SendExtras } from '../outbox/operations.js';
import { isYankiSendError, MAX_ATTACHMENTS, validateExtras } from '../outbox/validate.js';
import type { YankiSendErrorReason } from '../outbox/validate.js';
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
 * at once, at most ten, with the composer's text as the caption (and its typed mentions, and the
 * thread root when the composer is a thread's: {@link FileSetExtras}). Every file uploads on its own
 * (resuming from network cuts); the message enters the send queue only once every file of the
 * set has completed, so it never holds the conversation's send order while it uploads. A set
 * selected with `hold` (the web's draft: the uploads start when the files are chosen, the message
 * goes when the person sends) also waits for `send`, which gives it its caption. A cancelled
 * file leaves the set; a failed one keeps the set with retry and remove. Uploads in flight count as
 * pending work for the sign-out warning and the tab take-over (`ChatClient.addPendingWork`). A
 * reload cannot resume a set (T12): the next page finds it in the key/value area, cancels its
 * uploads (and their thumbnails) on the server and reports it through
 * {@link FileSender.interrupted} ("the upload was cancelled, add the file again"), except the files
 * a queued send already holds. The upload routes are called only while the effective level is 4
 * ("Düzey 4 (T14)").
 */

/** What a file message carries besides its caption (a subset of `SendExtras`). */
export type FileSetExtras = Pick<SendExtras, 'parentId' | 'mentions'>;

/** Why a set's message was not queued (`notQueued`): the send's refusal, or `storage`. */
export type NotQueuedReason = YankiSendErrorReason | 'storage';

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
  /**
   * Uploading, and waiting because the server cannot take files right now (it answered `503
   * unavailable`: the file share is out of reach); the upload goes on by itself. Absent otherwise
   * (a lost connection, another failure, progress).
   */
  serverUnavailable?: true;
}

export interface FileSetView {
  id: string;
  conversationId: string;
  caption: string;
  /** The thread root, when the set answers in a thread. */
  parentId?: string;
  files: readonly FileView[];
  /**
   * Selected with `hold` and not sent yet (a draft): its uploads run, its message waits for
   * {@link FileSender.send}. Absent once sent, and for a set selected without `hold`.
   */
  held?: true;
  /**
   * Every file completed but the message could not be queued (`notQueued`): the set stays;
   * `setCaption` and then `retrySet` queue it again, `cancelSet` gives it up.
   */
  notQueued?: NotQueuedReason;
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
  /** Every file of a set completed but its message was not queued; the set stays (`notQueued`). */
  notQueued: [setId: string, reason: NotQueuedReason];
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

/** How a set starts. */
export interface FileSelectOptions {
  /**
   * The uploads start at once but the message waits for {@link FileSender.send} (the person sends
   * when they are ready, T12); without it the message is queued as soon as every file completed.
   */
  hold?: boolean;
}

export interface FileSender extends EventSubscriber<FileSenderEvents> {
  /**
   * Start a set: validates every file against the contract's bounds (the size against M4's ceiling:
   * the node's own limit, possibly changed since it was announced, is the server's to apply), the
   * caption's length (throws {@link FileInputError}) and `extras` (throws `YankiSendError`, as
   * `ChatClient.send`) before anything is opened, then uploads them. Feature level 4 only.
   */
  select(
    conversationId: string,
    files: readonly FileInput[],
    caption?: string,
    extras?: FileSetExtras,
    options?: FileSelectOptions,
  ): string;
  /**
   * Send a held set: its caption and extras (checked as in `select`; a refusal throws and changes
   * nothing), then its message is queued once every file completed (at once if they have). A set
   * that is not held is left alone. File states are not looked at: a set holding a failed file is
   * released too (it goes without that file once it is removed); refusing it is the caller's job.
   */
  send(setId: string, caption: string, extras?: FileSetExtras): void;
  /** The sets in progress (uploading, holding a failed file, held, or not queued), oldest first. */
  sets(): FileSetView[];
  /**
   * Replace a set's caption (the composer's text) and, when given, its extras before it is
   * queued; checked as in `select` (throws {@link FileInputError} `caption-too-long`).
   */
  setCaption(setId: string, caption: string, extras?: FileSetExtras): void;
  /** Cancel one file: it leaves the set and its upload is removed on the server. */
  cancelFile(setId: string, key: string): void;
  /** Upload a failed file again (resuming where the server's record allows). */
  retryFile(setId: string, key: string): void;
  /** Queue the message of a set that was `notQueued` again (after its caption was fixed). */
  retrySet(setId: string): void;
  /** Cancel every file of a set; the set is gone. */
  cancelSet(setId: string): void;
  /** An upload is in flight, a set waits for a retry, or a held set waits for `send`. */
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
  /** The thumbnail's own upload (it counts against the unsent limit until its file is bound). */
  thumbnailId?: string;
  attachment?: StoredAttachment;
  controller?: AbortControllerLike;
}

interface SetRecord {
  id: string;
  conversationId: string;
  caption: string;
  extras: FileSetExtras;
  files: FileRecord[];
  /** Waits for `send` (`FileSelectOptions.hold`). */
  held?: boolean;
  /** The message is being queued: no second send, no more changes. */
  queuing?: boolean;
  notQueued?: NotQueuedReason;
}

/** `n` name, `u` the file's upload, `t` its thumbnail's. */
type Remembered = { c: string; f: { n: string; u?: string; t?: string }[] }[];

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
      f: set.files.map((f) => {
        const file: Remembered[number]['f'][number] = { n: f.name };
        if (f.uploadId !== undefined) file.u = f.uploadId;
        if (f.thumbnailId !== undefined) file.t = f.thumbnailId;
        return file;
      }),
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

  /** The upload routes may be called: the latest `Welcome` announced level 4 ("Düzey 4 (T14)"). */
  const allowed = (): boolean => chat.store.getState().featureLevel >= FEATURE_LEVEL_M4;
  /** Best effort: a session left behind expires on the server (24 h open, 7 days completed). */
  const cancel = (uploadId: string | undefined): void => {
    if (uploadId !== undefined && allowed()) api.cancel(uploadId).catch(() => undefined);
  };

  // What a previous page left: cancelled on the server, reported once. A file a queued send
  // already holds (the page went between the send's durability and this record's removal) is
  // neither cancelled nor reported: its message is in the queue (the outbox is loaded by
  // `ChatClient.start`, which resolves before the app creates the sender).
  const left: Promise<InterruptedSet[]> = options.kv
    .get(UPLOADS_KEY)
    .then(async (text) => {
      if (text === undefined) return [];
      await options.kv.delete(UPLOADS_KEY);
      const queued = new Set(
        chat.outbox.list().flatMap((e) => (e.attachments ?? []).map((a) => a.id.toLowerCase())),
      );
      const out: InterruptedSet[] = [];
      for (const set of JSON.parse(text) as Remembered) {
        const names: string[] = [];
        for (const file of set.f) {
          if (file.u !== undefined && queued.has(file.u.toLowerCase())) continue;
          cancel(file.u);
          cancel(file.t);
          names.push(file.n);
        }
        if (names.length > 0) out.push({ conversationId: set.c, names });
      }
      return out;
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
    delete file.serverUnavailable;
    const transfer = new Transfer(
      {
        api,
        timers,
        random,
        sha256,
        signal: controller.signal,
        maxFileBytes: chat.store.getState().limits.maxFileBytes,
        allowed,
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
                // Best effort: it gives up quickly, during an outage of the share too.
                maxAttempts: 3,
                unavailableUsesAttempts: true,
                allowed,
                onOpened: (thumbnailId) => {
                  // The file was cancelled, failed or restarted while the thumbnail opened.
                  if (file.controller !== controller || controller.signal.aborted) {
                    cancel(thumbnailId);
                    return;
                  }
                  file.thumbnailId = thumbnailId;
                  remember();
                },
              },
              thumbnail.source,
            )
              .thumbnail(id, thumbnail.source, thumbnail.mediaType)
              .catch((error: unknown) => {
                logger.info('a thumbnail was not uploaded', {
                  reason: error instanceof TransferError ? error.reason : 'error',
                });
                // An unfinished thumbnail session only holds a slot of the unsent limit.
                if (file.controller === controller && !controller.signal.aborted) {
                  cancel(file.thumbnailId);
                  delete file.thumbnailId;
                  remember();
                }
              });
          }
        },
        onServerUnavailable: (unavailable) => {
          if (file.controller !== controller) return;
          if (unavailable) file.serverUnavailable = true;
          else delete file.serverUnavailable;
          changed();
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
        delete file.serverUnavailable;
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
        delete file.serverUnavailable;
        // A session that cannot continue is opened afresh by a retry; the old one (and its
        // thumbnail) is given up on the server rather than left to hold the unsent limit.
        if (reason !== 'network') {
          controller.abort(); // its thumbnail stops too
          cancel(file.uploadId);
          cancel(file.thumbnailId);
          delete file.uploadId;
          delete file.thumbnailId;
        }
        remember();
        changed();
      });
  }

  /**
   * Every file is done: queue the message (T12), then forget the set. The set stays (and counts as
   * pending) until the queued send is durable, so no moment exists where neither holds the work.
   */
  async function queueIfDone(set: SetRecord): Promise<void> {
    if (sets.get(set.id) !== set || set.queuing === true || set.held === true) return;
    if (set.files.length === 0) return;
    if (!set.files.every((f) => f.state === 'done')) return;
    set.queuing = true;
    delete set.notQueued;
    let clientMsgId: string;
    try {
      clientMsgId = await chat.send(set.conversationId, set.caption, '', {
        ...set.extras,
        attachments: set.files.flatMap((f) => (f.attachment === undefined ? [] : [f.attachment])),
      });
    } catch (error) {
      // The set stays (its files completed, its work pending) until the user fixes the caption
      // and retries, or gives it up.
      const reason: NotQueuedReason = isYankiSendError(error) ? error.reason : 'storage';
      logger.warn('a file message was not queued', { reason });
      delete set.queuing;
      set.notQueued = reason;
      for (const cause of emitter.emit('notQueued', set.id, reason))
        logger.error('a file sender listener threw', { cause });
      changed();
      return;
    }
    sets.delete(set.id);
    remember();
    for (const cause of emitter.emit('queued', set.id, clientMsgId))
      logger.error('a file sender listener threw', { cause });
    changed();
  }

  function drop(file: FileRecord): void {
    file.controller?.abort();
    delete file.controller;
    cancel(file.uploadId);
    cancel(file.thumbnailId);
  }

  /** The caption and extras as the send will check them (lowercased ids). */
  function checked(caption: string, extras: FileSetExtras | undefined): FileSetExtras {
    const limits = chat.store.getState().limits;
    if (caption.length > limits.maxBodyLength) throw new FileInputError('caption-too-long');
    const out: FileSetExtras = {};
    if (extras?.parentId !== undefined) out.parentId = extras.parentId.toLowerCase();
    const mentions = extras?.mentions;
    if (mentions !== undefined && (mentions.userIds.length > 0 || mentions.everyone))
      out.mentions = {
        userIds: mentions.userIds.map((id) => id.toLowerCase()),
        everyone: mentions.everyone,
      };
    validateExtras(out.mentions, out.parentId, limits);
    return out;
  }

  return {
    on: (event, listener) => emitter.on(event, listener),
    once: (event, listener) => emitter.once(event, listener),
    off: (event, listener) => {
      emitter.off(event, listener);
    },
    listenerCount: (event) => emitter.listenerCount(event),

    select(conversationId, files, caption = '', extras, selectOptions) {
      const state = chat.store.getState();
      if (state.featureLevel < FEATURE_LEVEL_M4) throw new FileInputError('feature-level');
      if (files.length === 0) throw new FileInputError('no-files');
      if (files.length > MAX_ATTACHMENTS) throw new FileInputError('too-many-files');
      const setExtras = checked(caption, extras);
      const cid = conversationId.toLowerCase();
      // Every file is checked before anything is opened.
      const requests = files.map((input, index) => ({
        input,
        request: fileRequest(cid, input, index),
      }));
      const set: SetRecord = {
        id: `set-${(nextId++).toString()}`,
        conversationId: cid,
        caption,
        extras: setExtras,
        ...(selectOptions?.hold === true ? { held: true } : {}),
        files: requests.map(({ input, request }, index) => {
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
        ...(set.extras.parentId === undefined ? {} : { parentId: set.extras.parentId }),
        ...(set.held === true ? { held: true as const } : {}),
        ...(set.notQueued === undefined ? {} : { notQueued: set.notQueued }),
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
          if (f.serverUnavailable === true) view.serverUnavailable = true;
          return view;
        }),
      })),

    setCaption(setId, caption, extras) {
      const set = sets.get(setId);
      if (set === undefined || set.queuing === true) return;
      const next = checked(caption, extras ?? set.extras);
      set.caption = caption;
      set.extras = next;
    },

    send(setId, caption, extras) {
      const set = sets.get(setId);
      if (set?.held !== true) return;
      set.extras = checked(caption, extras ?? set.extras);
      set.caption = caption;
      delete set.held;
      changed();
      void queueIfDone(set);
    },

    retrySet(setId) {
      const set = sets.get(setId);
      if (set?.notQueued === undefined) return;
      void queueIfDone(set);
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
