// The first-load half of the file interface (docs/m4-plan.md T12): what the button, a drop and a
// paste hand over, held here until the lazy part takes it. Files given before the part has loaded
// (or while it cannot load: no network) wait in this list for the page's life; nothing is lost.
import type { ChatClient, KvStore } from '@yanki/core';
import type { DraftStore } from '@yanki/hooks';
import { useSyncExternalStore } from 'react';

/** Where files go: a conversation, or one of its threads (`parentId`, the thread panel's field). */
export interface FileTarget {
  readonly conversationId: string;
  readonly parentId?: string | undefined;
}

/** One selection, drop or paste: one message (T12). */
export interface Handoff {
  readonly target: FileTarget;
  readonly files: readonly File[];
  /** From the clipboard: a picture has no name of its own there and gets one. */
  readonly pasted: boolean;
}

/**
 * `UPLOADS_KEY` of `@yanki/core/uploads` (the module is lazy; a unit test keeps the two equal): the
 * local key/value entry a page with unfinished uploads leaves for the next one.
 */
export const UPLOADS_KEY = 'yanki.uploads.v1';

/** The running engine the uploads belong to (set by `attach.ts`). */
export interface FilesHost {
  readonly client: ChatClient;
  readonly kv: KvStore;
  /** The writing fields' drafts (a caption that went with its files is emptied there too). */
  readonly drafts: DraftStore;
}

/**
 * What the lazy part reaches of this module, handed to it when it loads (`connectFiles`): the lazy
 * chunks import nothing of the first load beyond what other lazy parts already share, since a
 * module both sides import becomes a chunk of its own and each such chunk costs the first load.
 */
export interface FilesBridge {
  readonly host: () => FilesHost | null;
  readonly take: () => Handoff[];
  readonly subscribe: (listener: () => void) => () => void;
  readonly setStopper: (stop: (cancel: boolean) => Promise<void>) => void;
}

const waiting: Handoff[] = [];
const listeners = new Set<() => void>();
let wanted = false;
let host: FilesHost | null = null;
let stopper: ((cancel: boolean) => Promise<void>) | undefined;

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

function notify(): void {
  for (const listener of listeners) listener();
}

/** The lazy part is needed (files were given, or a previous page left unfinished uploads). */
export function wantFiles(): void {
  wanted = true;
  notify();
}

/** Hands files over (one selection, drop or paste); the writing fields mount the lazy part. */
export function handFiles(target: FileTarget, files: FileList | null, pasted = false): void {
  if (files === null || files.length === 0) return;
  waiting.push({ target, files: [...files], pasted });
  wantFiles();
}

/** Files were handed over and the lazy part has not taken them yet (pending work, T12). */
export function filesWaiting(): boolean {
  return waiting.length > 0;
}

/** Whether the writing fields draw the lazy part (once true, for the page's life). */
export function useFilesWanted(): boolean {
  return useSyncExternalStore(subscribe, () => wanted);
}

export function setFilesHost(next: FilesHost | null): void {
  host = next;
  notify();
}

/** Stops the uploads with the engine (nothing to do while the lazy part was never loaded). */
export function stopFiles(cancel: boolean): Promise<void> {
  return stopper?.(cancel) ?? Promise.resolve();
}

export const filesBridge: FilesBridge = {
  host: () => host,
  take: () => waiting.splice(0),
  subscribe,
  setStopper: (stop) => {
    stopper = stop;
  },
};
