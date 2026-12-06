import type { ChatClient, MessageMentions } from '@yanki/core';
import { createFileSender, FileInputError, MAX_FILE_BYTES_CEILING } from '@yanki/core/uploads';
import type {
  FileInput,
  FileInputErrorReason,
  FileSender,
  FileSetView,
  InterruptedSet,
} from '@yanki/core/uploads';
import type { FilesBridge, FileTarget, FilesHost, Handoff, Sending } from '../hand.ts';
import { blobSource, pictureFields } from './thumbnail.ts';

/**
 * The lazy part of the file interface (docs/m4-plan.md T12): the upload module of the client core
 * (`@yanki/core/uploads`, a lazy entry of its own) with what the web gives it: the files, their
 * thumbnails, the composer's text as the caption. Rules as the person meets them:
 *
 * - One selection, drop or paste is one message: at most ten files; more, an empty file or one over
 *   M4's ceiling is refused before anything is opened, with the reason (the node's own limit may
 *   have changed since it was announced: its answer to the open tells). A blocked type is refused by
 *   the server when the upload is opened (the list is the administrator's and is not announced):
 *   before any byte of the file is sent; the file then waits with "remove" only.
 * - A selection is a draft set of its field: its uploads start at once, its message waits until the
 *   person sends. Sending takes the field's text as the caption of its oldest draft set (later ones
 *   go without one), empties the field and sends every draft set of it; a set still uploading is
 *   then outgoing and is queued when its uploads finish. A send made while a selection is still
 *   being prepared applies to it. The one refusal: a draft set holds a failed file.
 * - A failed file keeps its set in the field with "try again" and "remove"; a set whose message
 *   could not be queued offers "try again" and "give up". An outgoing set given up puts its caption
 *   back into its field, above what was typed since.
 * - Leaving the page while an upload runs asks first; a reload cancels the uploads on the server
 *   and the next page says which files to add again.
 */

/** Why a selection was refused before any upload was opened. */
export interface Refusal {
  /** `not-accepted`: the server's rules for a message refuse what was sent with the files. */
  readonly reason: FileInputErrorReason | 'not-accepted';
  /** The file at fault, when one is. */
  readonly name?: string;
}

/** A selection whose pictures are still being prepared (thumbnails), before its uploads start. */
export interface Preparing {
  readonly id: number;
  readonly key: string;
  readonly names: readonly string[];
  /** The person sent already: it goes once its uploads finish. */
  readonly sending?: Sending | undefined;
}

export interface FilesSnapshot {
  readonly sets: readonly FileSetView[];
  readonly preparing: readonly Preparing[];
  /** The latest refusal per field (`targetKey`). */
  readonly refusals: ReadonlyMap<string, Refusal>;
  /** Per field: a send refused because a draft set holds a failed file (a new number each time). */
  readonly blocked: ReadonlyMap<string, number>;
  /** What a previous page left unfinished. */
  readonly interrupted: readonly InterruptedSet[];
}

/** What a field is told about its sets (to say it to assistive technology). */
export type FieldNotice = 'outgoing' | 'queued' | 'blocked';

const NO_CAPTION: Sending = { caption: '', back: () => undefined };

/** Identity of a field: its conversation, and its thread when there is one (`hand.ts`'s rule). */
export function targetKey(target: FileTarget): string {
  return target.parentId === undefined
    ? target.conversationId
    : `${target.conversationId}/${target.parentId}`;
}

/** The key of a set's field. */
export function setKey(set: Pick<FileSetView, 'conversationId' | 'parentId'>): string {
  return targetKey({ conversationId: set.conversationId, parentId: set.parentId });
}

const EXTENSIONS: Readonly<Record<string, string>> = {
  'image/png': 'png',
  'image/jpeg': 'jpg',
  'image/gif': 'gif',
  'image/webp': 'webp',
  'image/bmp': 'bmp',
};

/**
 * Whether a pasted file came with a name of its own (a file copied in the file manager keeps it);
 * a screenshot or a copied image comes with none, or with the browsers' generic "image.png".
 */
export function hasOwnName(name: string): boolean {
  const trimmed = name.trim();
  return trimmed !== '' && !/^image\.(png|jpe?g|gif|webp|bmp)$/i.test(trimmed);
}

/** The name of a pasted picture that has none of its own: "Görsel 2026-12-06 143205.png". */
export function pastedName(type: string, at: Date, word: (stamp: string) => string): string {
  const two = (n: number) => String(n).padStart(2, '0');
  const stamp = `${String(at.getFullYear())}-${two(at.getMonth() + 1)}-${two(at.getDate())} ${two(at.getHours())}${two(at.getMinutes())}${two(at.getSeconds())}`;
  const extension = EXTENSIONS[type];
  const base = word(stamp);
  return extension === undefined ? base : `${base}.${extension}`;
}

/** A selection being prepared, as the runtime holds it. */
interface Job {
  readonly id: number;
  readonly key: string;
  readonly names: readonly string[];
  sending?: Sending | undefined;
  cancelled: boolean;
}

/** The upload of one client: a sender and what the fields see of it. */
export class FilesRuntime {
  readonly sender: FileSender;
  readonly client: ChatClient;
  private snapshot: FilesSnapshot;
  private readonly listeners = new Set<() => void>();
  private readonly preparing = new Map<number, Job>();
  private readonly refusals = new Map<string, Refusal>();
  private readonly blocked = new Map<string, number>();
  private interruptedSets: readonly InterruptedSet[] = [];
  private nextPreparing = 1;
  /** The selection number of each set (its preparing job's id): the order the person chose them in. */
  private readonly order = new Map<string, number>();
  /** The sets the person sent and that are not queued yet: their field, and what they carry. */
  private readonly outgoing = new Map<string, { key: string; sending: Sending }>();
  /** Per field on the page: how it says what happened to its sets. */
  private readonly notices = new Map<string, (notice: FieldNotice) => void>();
  private readonly offs: (() => void)[] = [];
  /** The words of a pasted picture's name, in the page's language (the fields set it). */
  private pastedWord: (stamp: string) => string = (stamp) => stamp;

  setPastedWord(word: (stamp: string) => string): void {
    this.pastedWord = word;
  }

  constructor(host: FilesHost) {
    this.client = host.client;
    this.sender = createFileSender(host.client, {
      baseUrl: window.location.origin,
      fetch: (url, init) => window.fetch(url, init as RequestInit),
      credentials: 'include',
      kv: host.kv,
      logger: {
        debug: () => undefined,
        info: () => undefined,
        warn: (message, context) => {
          console.warn(`[yanki] ${message}`, context ?? '');
        },
        error: (message, context) => {
          console.error(`[yanki] ${message}`, context ?? '');
        },
      },
    });
    this.snapshot = {
      sets: [],
      preparing: [],
      refusals: new Map(),
      blocked: new Map(),
      interrupted: [],
    };
    this.offs.push(
      this.sender.on('changed', () => {
        this.update();
      }),
      this.sender.on('queued', (setId) => {
        const sent = this.outgoing.get(setId);
        this.outgoing.delete(setId);
        if (sent !== undefined) this.notices.get(sent.key)?.('queued');
      }),
      // A selection whose thumbnails are still being made counts for the sign-out warning (T12);
      // the sender counts its sets (drafts included) itself.
      host.client.addPendingWork(() => this.preparing.size > 0),
    );
    void this.sender.interrupted().then((left) => {
      this.interruptedSets = left;
      this.update();
    });
    const leaving = (event: BeforeUnloadEvent): void => {
      if (this.sender.hasPending() || this.preparing.size > 0) event.preventDefault();
    };
    const gone = (event: PageTransitionEvent): void => {
      // The page goes for good (a reload, a navigation): the transfers stop; their record stays
      // for the next page, which cancels them on the server and says so.
      if (!event.persisted) void this.sender.dispose();
    };
    window.addEventListener('beforeunload', leaving);
    window.addEventListener('pagehide', gone);
    this.offs.push(
      () => {
        window.removeEventListener('beforeunload', leaving);
      },
      () => {
        window.removeEventListener('pagehide', gone);
      },
    );
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  getSnapshot = (): FilesSnapshot => this.snapshot;

  private update(): void {
    const sets = this.sender.sets();
    // A refused send is said at its failed file until no draft of the field holds one.
    for (const key of this.blocked.keys())
      if (!sets.some((set) => set.held === true && setKey(set) === key && failedIn(set)))
        this.blocked.delete(key);
    for (const id of this.order.keys())
      if (!sets.some((set) => set.id === id)) this.order.delete(id);
    this.snapshot = {
      sets,
      preparing: [...this.preparing.values()]
        .filter((job) => !job.cancelled)
        .map(({ id, key, names, sending }) => ({ id, key, names, sending })),
      refusals: new Map(this.refusals),
      blocked: new Map(this.blocked),
      interrupted: this.interruptedSets,
    };
    for (const listener of this.listeners) listener();
  }

  /** The files handed over (a button, a drop, a paste): one set each. */
  take(handoffs: readonly Handoff[]): void {
    for (const handoff of handoffs) void this.attach(handoff);
  }

  private refuse(key: string, reason: Refusal['reason'], name?: string): void {
    this.refusals.set(key, name === undefined ? { reason } : { reason, name });
    this.update();
  }

  /** Forgets a field's refusal (the person read it, or acted again). */
  dismiss(key: string): void {
    if (this.refusals.delete(key)) this.update();
  }

  dismissInterrupted(conversationId: string): void {
    this.interruptedSets = this.interruptedSets.filter((s) => s.conversationId !== conversationId);
    this.update();
  }

  private async attach({ target, files, pasted }: Handoff): Promise<void> {
    const key = targetKey(target);
    this.refusals.delete(key);
    const state = this.client.store.getState();
    // The contract's bounds before anything is prepared or opened (the core checks them again).
    const refusal = refusalOf(files, state.featureLevel);
    if (refusal !== undefined) {
      this.refuse(key, refusal.reason, refusal.name);
      return;
    }
    const now = new Date();
    const names = files.map((file) =>
      pasted && file.type.startsWith('image/') && !hasOwnName(file.name)
        ? pastedName(file.type, now, this.pastedWord)
        : file.name,
    );
    const job: Job = { id: this.nextPreparing++, key, names, cancelled: false };
    this.preparing.set(job.id, job);
    this.update();
    const inputs: FileInput[] = [];
    try {
      for (const [index, file] of files.entries()) {
        const fields = await pictureFields(file);
        if (job.cancelled) return;
        inputs.push({
          source: blobSource(file),
          name: names[index] ?? file.name,
          mediaType: file.type,
          ...fields,
        });
      }
    } finally {
      this.preparing.delete(job.id);
    }
    // A draft until the person sends; sent already while it was being prepared: it goes as is.
    let sent = job.sending;
    const select = (with_: Sending | undefined): string =>
      this.sender.select(
        target.conversationId,
        inputs,
        with_?.caption ?? '',
        extrasOf(target, with_?.mentions),
        { hold: with_ === undefined },
      );
    try {
      let setId: string;
      try {
        setId = select(sent);
      } catch (error) {
        // What was sent with the files is refused now (limits announced since the send): the
        // files stay as a draft and the text goes back to its field, to be sent again.
        if (sent === undefined || error instanceof FileInputError) throw error;
        const back = sent.back;
        sent = undefined;
        back();
        setId = select(undefined);
      }
      this.order.set(setId, job.id);
      if (sent !== undefined) this.outgoing.set(setId, { key, sending: sent });
    } catch (error) {
      sent?.back();
      if (error instanceof FileInputError) {
        const at = error.index === undefined ? undefined : names[error.index];
        this.refuse(key, error.reason, at);
      } else this.refuse(key, 'not-accepted');
      return;
    }
    this.update();
  }

  /** A selection still being prepared is given up (a text sent with it goes back to its field). */
  cancelPreparing(id: number): void {
    const job = this.preparing.get(id);
    if (job === undefined) return;
    job.cancelled = true;
    this.preparing.delete(id);
    job.sending?.back();
    this.update();
  }

  /**
   * The person sends from a field (`hand.ts`'s `sendFiles`): every draft set of the field goes,
   * oldest first, the oldest with the text; a selection still being prepared goes once it is a set.
   * `false` when the field has none (the text goes alone); `null`, with nothing sent, when a draft
   * set holds a failed file (the field says it must be tried again or removed first).
   */
  send = (target: FileTarget, sending: Sending): boolean | null => {
    const key = targetKey(target);
    const drafts = this.sender.sets().filter((set) => set.held === true && setKey(set) === key);
    const jobs = [...this.preparing.values()].filter(
      (job) => job.key === key && !job.cancelled && job.sending === undefined,
    );
    if (drafts.length === 0 && jobs.length === 0) return false;
    if (drafts.some(failedIn)) {
      this.blocked.set(key, (this.blocked.get(key) ?? 0) + 1);
      this.update();
      this.notices.get(key)?.('blocked');
      return null;
    }
    this.blocked.delete(key);
    // In the order the person chose them: the oldest selection carries the text.
    const chosen = [
      ...drafts.map((set) => ({ at: this.order.get(set.id) ?? 0, set, job: undefined })),
      ...jobs.map((job) => ({ at: job.id, set: undefined, job })),
    ].sort((a, b) => a.at - b.at);
    let carried: Sending | undefined;
    for (const { set, job } of chosen) {
      const own = carried === undefined ? sending : NO_CAPTION;
      if (job !== undefined) {
        job.sending = own;
        carried = own;
        continue;
      }
      try {
        this.sender.send(set.id, own.caption, extrasOf(target, own.mentions));
      } catch {
        // The caption or its mentions are refused (the field checks them first): nothing went.
        if (carried === undefined) return null;
        continue;
      }
      carried = own;
      this.outgoing.set(set.id, { key, sending: own });
    }
    this.update();
    if (jobs.length > 0 || drafts.some((set) => set.files.some((file) => file.state !== 'done')))
      this.notices.get(key)?.('outgoing');
    return true;
  };

  /** How a field on the page says what happened to its sets; `null` when it goes. */
  setNotice(key: string, notice: ((what: FieldNotice) => void) | null): void {
    if (notice === null) this.notices.delete(key);
    else this.notices.set(key, notice);
  }

  /** A set given up. */
  cancelSet(setId: string): void {
    this.sender.cancelSet(setId);
    this.release(setId);
  }

  /** A file removed; a set with no file left is gone. */
  cancelFile(setId: string, key: string): void {
    this.sender.cancelFile(setId, key);
    if (!this.sender.sets().some((set) => set.id === setId)) this.release(setId);
  }

  /** A set that went before it was queued: what the person wrote with it goes back to its field. */
  private release(setId: string): void {
    const sent = this.outgoing.get(setId);
    this.outgoing.delete(setId);
    if (sent !== undefined && sent.sending.caption !== '') sent.sending.back();
    this.update();
  }

  async stop(cancel: boolean): Promise<void> {
    for (const off of this.offs.splice(0)) off();
    for (const job of this.preparing.values()) job.cancelled = true;
    this.preparing.clear();
    await this.sender.dispose({ cancel });
  }
}

/**
 * The contract's bounds of a selection before anything is prepared or opened (the core checks
 * them again in `select`): level 4, at most ten files, none empty, none over M4's ceiling. A file
 * over the limit the node announced (it may be old) is the server's to refuse when it is opened.
 */
export function refusalOf(files: readonly File[], featureLevel: number): Refusal | undefined {
  if (featureLevel < 4) return { reason: 'feature-level' };
  if (files.length > 10) return { reason: 'too-many-files' };
  for (const file of files) {
    if (file.size < 1) return { reason: 'empty-file', name: file.name };
    if (file.size > MAX_FILE_BYTES_CEILING) return { reason: 'file-too-large', name: file.name };
  }
  return undefined;
}

/** A set holding a failed file. */
export function failedIn(set: Pick<FileSetView, 'files'>): boolean {
  return set.files.some((file) => file.state === 'failed');
}

function extrasOf(
  target: FileTarget,
  mentions: MessageMentions | undefined,
): { parentId?: string; mentions?: MessageMentions } {
  return {
    ...(target.parentId === undefined ? {} : { parentId: target.parentId }),
    ...(mentions === undefined ? {} : { mentions }),
  };
}

let current: FilesRuntime | null = null;
let bridge: FilesBridge | null = null;

/** The first load hands its side over when this part loads (`hand.ts`). */
export function connectFiles(next: FilesBridge): void {
  if (bridge !== null) return;
  bridge = next;
  next.setStopper(async (cancel) => {
    const stopping = current;
    current = null;
    await stopping?.stop(cancel);
  });
  // A send from a field: what waits to be taken is taken first (it is newer than the sets). A
  // plain text before any file of this page makes no runtime (the part may be loaded on idle).
  next.setSender((target, sending) => {
    if (current === null && !next.waiting()) return false;
    drainHandoffs();
    return current === null ? false : current.send(target, sending);
  });
  // Files handed over while the runtime exists.
  next.subscribe(() => {
    if (current !== null) drainHandoffs();
  });
}

/** The runtime of the running engine (made on first use); `null` while no engine runs. */
export function filesRuntime(): FilesRuntime | null {
  const host = bridge?.host() ?? null;
  if (host === null) return null;
  current ??= new FilesRuntime(host);
  return current;
}

/** Takes what was handed over (the fields call it once they are on the page). */
export function drainHandoffs(): void {
  const runtime = filesRuntime();
  if (runtime !== null && bridge !== null) runtime.take(bridge.take());
}
