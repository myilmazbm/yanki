import { Fragment, useEffect, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';

/**
 * What a person opened from a row and must not lose with it (m5-fix-web-threads). A row leaves
 * the page whenever the virtual list stops drawing it (new messages, a scroll, a jump) or the thread
 * panel closes; an edit in progress or an open picture would go with it. Such a part is drawn above the rows, by
 * {@link KeptParts}, for as long as the conversation is open. A row at rest pays one lookup when
 * it mounts and holds no subscription.
 */
interface KeptPart {
  readonly conversationId: string;
  readonly node: ReactNode;
  /** An edit's: the element its field is drawn into, which moves from row to row. */
  readonly edit?: KeptEdit;
}

export interface KeptEdit {
  readonly box: HTMLElement;
  /** Ends the editing state of the row that shows the field now. */
  done: () => void;
  /** What had the focus in the field when its row left. */
  focused?: HTMLElement | undefined;
}

let parts: ReadonlyMap<string, KeptPart> = new Map();
const listeners = new Set<() => void>();

function publish(next: ReadonlyMap<string, KeptPart>): void {
  parts = next;
  for (const listener of [...listeners]) listener();
}

/** Draws `part` above the rows under `key`; `undefined` ends it. */
export function keep(key: string, part: KeptPart | undefined): void {
  const next = new Map(parts);
  if (part === undefined) next.delete(key);
  else next.set(key, part);
  publish(next);
}

/**
 * Shows `node` (the picture viewer) above the rows until it is called with `null`: it stays open
 * whatever the list behind it does. One at a time.
 */
export function showAbove(conversationId: string, node: ReactNode): void {
  keep('above', node === null ? undefined : { conversationId, node });
}

/** The edit in progress of the row `key`, if any (a row reads it when it mounts). */
export function keptEdit(key: string): KeptEdit | undefined {
  return parts.get(key)?.edit;
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

const getParts = (): ReadonlyMap<string, KeptPart> => parts;

/** The kept parts of the open conversation; leaving the conversation ends them. */
export function KeptParts({ conversationId }: { readonly conversationId: string }) {
  const kept = useSyncExternalStore(subscribe, getParts);
  useEffect(
    () => () => {
      publish(new Map([...parts].filter(([, part]) => part.conversationId !== conversationId)));
    },
    [conversationId],
  );
  return [...kept].map(([key, part]) =>
    part.conversationId === conversationId ? <Fragment key={key}>{part.node}</Fragment> : null,
  );
}

/** The row in `list` whose editor the person is typing in. */
export function typedRow(list: Element | null): Element | null {
  const active = document.activeElement;
  return active instanceof HTMLTextAreaElement && list?.contains(active) === true
    ? active.closest('[data-row]')
    : null;
}
