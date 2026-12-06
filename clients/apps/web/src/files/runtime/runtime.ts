import type { ChatClient, MessageMentions } from '@yanki/core';
import { createFileSender, FileInputError } from '@yanki/core/uploads';
import type {
  FileInput,
  FileInputErrorReason,
  FileSender,
  FileSetView,
  InterruptedSet,
} from '@yanki/core/uploads';
import type { FilesBridge, FileTarget, FilesHost, Handoff } from '../hand.ts';
import { blobSource, pictureFields } from './thumbnail.ts';

/**
 * The lazy part of the file interface (docs/m4-plan.md T12): the upload module of the client core
 * (`@yanki/core/uploads`, a lazy entry of its own) with what the web gives it: the files, their
 * thumbnails, the composer's text as the caption. Rules as the person meets them:
 *
 * - One selection, drop or paste is one message: at most ten files; more, an empty file or one over
 *   the node's announced limit is refused before anything is opened, with the reason. A blocked type
 *   is refused by the server when the upload is opened (the list is the administrator's and is not
 *   announced): before any byte of the file is sent; the file then waits with "remove" only.
 * - The text in the writing field is the caption: it follows the field until every upload of the
 *   set has completed and the message is queued; the field is then emptied. Only the oldest set of
 *   a field carries the caption: a second selection made while the first uploads goes without one.
 * - A failed file keeps the set in the field with "try again" and "remove"; a set whose message
 *   could not be queued offers "try again" and "give up".
 * - Leaving the page while an upload runs asks first; a reload cancels the uploads on the server
 *   and the next page says which files to add again.
 */

/** Why a selection was refused before any upload was opened. */
export interface Refusal {
  readonly reason: FileInputErrorReason;
  /** The file at fault, when one is. */
  readonly name?: string;
}

/** What a writing field tells the uploads about its text (T12: it is the caption). */
export interface CaptionSource {
  /** The caption as it would be sent (normalized wire body). */
  readonly caption: string;
  readonly mentions: MessageMentions;
  /** The field's draft, to empty it once the caption went with the message. */
  readonly draft: string;
}

/** A selection whose pictures are still being prepared (thumbnails), before its uploads start. */
export interface Preparing {
  readonly id: number;
  readonly key: string;
  readonly names: readonly string[];
}

export interface FilesSnapshot {
  readonly sets: readonly FileSetView[];
  readonly preparing: readonly Preparing[];
  /** The latest refusal per field (`targetKey`). */
  readonly refusals: ReadonlyMap<string, Refusal>;
  /** What a previous page left unfinished. */
  readonly interrupted: readonly InterruptedSet[];
}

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

/** The upload of one client: a sender and what the fields see of it. */
export class FilesRuntime {
  readonly sender: FileSender;
  readonly client: ChatClient;
  private readonly host: FilesHost;
  private snapshot: FilesSnapshot;
  private readonly listeners = new Set<() => void>();
  private readonly preparing = new Map<number, Preparing & { cancelled: boolean }>();
  private readonly refusals = new Map<string, Refusal>();
  private interruptedSets: readonly InterruptedSet[] = [];
  private nextPreparing = 1;
  /** Per field: its text, as the field last reported it. */
  private readonly captions = new Map<string, CaptionSource>();
  /** The set that carries a field's caption, and the draft its caption came from. */
  private readonly owners = new Map<string, { setId: string; draft: string }>();
  /** Per field: how its text is emptied while it is on the page. */
  private readonly clearers = new Map<string, (draft: string) => void>();
  private readonly offs: (() => void)[] = [];
  /** The words of a pasted picture's name, in the page's language (the fields set it). */
  private pastedWord: (stamp: string) => string = (stamp) => stamp;

  setPastedWord(word: (stamp: string) => string): void {
    this.pastedWord = word;
  }

  constructor(host: FilesHost) {
    this.client = host.client;
    this.host = host;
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
    this.snapshot = { sets: [], preparing: [], refusals: new Map(), interrupted: [] };
    this.offs.push(
      this.sender.on('changed', () => {
        this.update();
      }),
      this.sender.on('queued', (setId) => {
        this.sent(setId);
      }),
      // A selection whose thumbnails are still being made counts for the sign-out warning (T12);
      // the sender counts its sets itself.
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
    this.snapshot = {
      sets: this.sender.sets(),
      preparing: [...this.preparing.values()].filter((p) => !p.cancelled),
      refusals: new Map(this.refusals),
      interrupted: this.interruptedSets,
    };
    for (const listener of this.listeners) listener();
  }

  /** The files handed over (a button, a drop, a paste): one set each. */
  take(handoffs: readonly Handoff[]): void {
    for (const handoff of handoffs) void this.attach(handoff);
  }

  private refuse(key: string, reason: FileInputErrorReason, name?: string): void {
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
    const refusal = refusalOf(files, state.featureLevel, state.limits.maxFileBytes);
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
    const job = { id: this.nextPreparing++, key, names, cancelled: false };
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
    // The oldest set of a field carries its text; a later one goes without a caption.
    const owned = this.owners.has(key);
    const text = owned ? undefined : this.captions.get(key);
    try {
      const setId = this.sender.select(
        target.conversationId,
        inputs,
        text?.caption ?? '',
        extrasOf(target, text?.mentions),
      );
      if (!owned) this.owners.set(key, { setId, draft: text?.draft ?? '' });
    } catch (error) {
      if (error instanceof FileInputError) {
        const at = error.index === undefined ? undefined : names[error.index];
        this.refuse(key, error.reason, at);
        return;
      }
      throw error;
    }
    this.update();
  }

  /** A selection still being prepared is given up. */
  cancelPreparing(id: number): void {
    const job = this.preparing.get(id);
    if (job === undefined) return;
    job.cancelled = true;
    this.preparing.delete(id);
    this.update();
  }

  /**
   * The field's text changed (or the field appeared): its oldest set's caption follows it. A text
   * over the length limit is not taken (the field says so; the set keeps the last text it took).
   */
  follow(target: FileTarget, source: CaptionSource): void {
    const key = targetKey(target);
    this.captions.set(key, source);
    const owner = this.owners.get(key);
    if (owner === undefined) return;
    try {
      this.sender.setCaption(owner.setId, source.caption, extrasOf(target, source.mentions));
      owner.draft = source.draft;
    } catch {
      // Too long: the field shows the counter in red.
    }
  }

  /** How the field empties itself while it is on the page; `null` when it goes. */
  setClearer(key: string, clear: ((draft: string) => void) | null): void {
    if (clear === null) this.clearers.delete(key);
    else this.clearers.set(key, clear);
  }

  /** A set's message was queued: its caption went with it, so its field is emptied. */
  private sent(setId: string): void {
    for (const [key, owner] of this.owners) {
      if (owner.setId !== setId) continue;
      this.owners.delete(key);
      const clear = this.clearers.get(key);
      if (clear !== undefined) clear(owner.draft);
      else {
        // The field is not on the page: its stored draft goes when it is still that text.
        const { drafts } = this.host;
        if (drafts.get(key) === owner.draft && owner.draft !== '') drafts.set(key, '');
      }
      // The next set of the field (if any) carries the field's text from now on: the field reports
      // it at its next change (emptied now, so at once).
      const next = this.sender.sets().find((set) => setKey(set) === key);
      if (next !== undefined) this.owners.set(key, { setId: next.id, draft: '' });
    }
  }

  /** A set given up: the next one of its field carries the caption. */
  cancelSet(setId: string): void {
    this.sender.cancelSet(setId);
    this.release(setId);
  }

  /** A file removed; a set with no file left is gone. */
  cancelFile(setId: string, key: string): void {
    this.sender.cancelFile(setId, key);
    if (!this.sender.sets().some((set) => set.id === setId)) this.release(setId);
  }

  private release(setId: string): void {
    for (const [key, owner] of this.owners) {
      if (owner.setId !== setId) continue;
      this.owners.delete(key);
      const next = this.sender.sets().find((set) => setKey(set) === key);
      if (next !== undefined) {
        this.owners.set(key, { setId: next.id, draft: '' });
        const text = this.captions.get(key);
        if (text !== undefined) this.follow(parseKey(key), text);
      }
    }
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
 * them again in `select`): level 4, at most ten files, none empty, none over the node's limit.
 */
export function refusalOf(
  files: readonly File[],
  featureLevel: number,
  maxFileBytes: number,
): Refusal | undefined {
  if (featureLevel < 4) return { reason: 'feature-level' };
  if (files.length > 10) return { reason: 'too-many-files' };
  for (const file of files) {
    if (file.size < 1) return { reason: 'empty-file', name: file.name };
    if (file.size > maxFileBytes) return { reason: 'file-too-large', name: file.name };
  }
  return undefined;
}

function parseKey(key: string): FileTarget {
  const [conversationId = '', parentId] = key.split('/');
  return parentId === undefined ? { conversationId } : { conversationId, parentId };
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

/** Takes what was handed over (the fields call it once they told their text). */
export function drainHandoffs(): void {
  const runtime = filesRuntime();
  if (runtime !== null && bridge !== null) runtime.take(bridge.take());
}
