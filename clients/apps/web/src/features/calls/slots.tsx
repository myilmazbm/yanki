// The calls' slots in the first load (docs/m5-plan.md "Dalga 2'nin sırası"): a first-load screen
// places a named slot, which draws nothing until the calls chunk (loaded when the page is idle,
// `loader.tsx`) has registered what to draw there. Tiny on purpose: everything about calls is in
// the chunk.
import { createElement, useSyncExternalStore } from 'react';
import type { ComponentType } from 'react';

/**
 * Where a first-load screen leaves room for calls:
 * - `conversation-header`: in a conversation's header, beside its actions (the call and meeting
 *   buttons);
 * - `conversation-banner`: above a conversation's timeline (the "live, join" band, T11);
 * - `call-back`: on a call card's row ("call back").
 */
export type CallSlotName = 'conversation-header' | 'conversation-banner' | 'call-back';

/** What a slot's renderer gets. */
export interface CallSlotProps {
  readonly conversationId: string;
  /** A control inside a list row: the row's tab stop (`0` on the active row, else `-1`). */
  readonly tabIndex?: number;
}

const renderers = new Map<CallSlotName, ComponentType<CallSlotProps>>();
const listeners = new Set<() => void>();

/**
 * Draws `component` in every slot named `name` (the last registration wins). Called by the calls
 * chunk when it loads; returns the unregister.
 */
export function registerCallSlot(
  name: CallSlotName,
  component: ComponentType<CallSlotProps>,
): () => void {
  renderers.set(name, component);
  for (const listener of [...listeners]) listener();
  return () => {
    if (renderers.get(name) !== component) return;
    renderers.delete(name);
    for (const listener of [...listeners]) listener();
  };
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** A place for calls in a first-load screen: nothing until the calls chunk draws there. */
export function CallSlot({ name, ...props }: CallSlotProps & { readonly name: CallSlotName }) {
  const Renderer = useSyncExternalStore(subscribe, () => renderers.get(name));
  return Renderer === undefined ? null : createElement(Renderer, props);
}
