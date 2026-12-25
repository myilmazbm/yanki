// What the call surfaces of a conversation share (docs/m5-plan.md K8, T11; m5-web-surfaces): the
// header's buttons, the "live, join" band and a call card's "call back" act through here, so a
// start or a join in flight is one per conversation whichever of them was pressed, and its refusal
// is told once, in the band's place above the timeline.
//
// - One request per conversation at a time: a press while one is on its way does nothing.
// - A refusal is a sentence (`SurfaceNote`); "ring not allowed" is never a fault: it turns into the
//   offer of a meeting, and the conversation is not offered a call again in this session.
// - Whether a group may be rung (`ringMaxMembers`, `docs/protocol.md` "Arama uçları") needs its
//   member count: the conversation view does not carry it, so the member list is read once per
//   group and session, and again after the store marks the members stale. A failed first read is
//   tried once more; a failed re-read keeps the count last read.
// - A press that would take this device out of the call it is in asks first, with the
//   question of the meeting link; its dialog is a lazy chunk the press loads. One that cannot be
//   loaded leaves nothing: the network's sentence is shown. Answering on the ring's own box is the
//   person's choice there and is not asked again (`ring/`).
// - After a start or a join the call belongs to the call window (`openCallWindow`).
import type { ChatClient } from '@yanki/core';
import { normalizeId } from '@yanki/hooks';
import type { ComponentType } from 'react';
import type { CallProblem, CallResult, CallsClient, CallView } from '@yanki/core/calls';
import { openCallWindow } from '../window.tsx';
import type { LeaveQuestionProps } from './question/LeaveQuestion.tsx';

/**
 * What a surface tells about a refused request (drawn in the band's place), or asks: `leave` is a
 * press that would leave the call this device is in and waits for the person's word.
 */
export type SurfaceNote =
  | { readonly kind: 'ring-not-allowed' }
  | {
      readonly kind: 'leave';
      readonly action: AskedAction;
      /** The dialog (`./question/`), as the press loaded it. */
      readonly Question: ComponentType<LeaveQuestionProps>;
    }
  | { readonly kind: 'problem'; readonly problem: CallProblem; readonly action: 'start' | 'join' };

/** Whether a conversation may be rung: unknown while its member count is being read. */
export type RingVerdict = 'yes' | 'no' | 'unknown';

interface Surfaces {
  readonly busy: Set<string>;
  readonly notes: Map<string, SurfaceNote>;
  /** A group's member count by conversation, as last read. */
  readonly members: Map<string, number>;
  /** Groups whose member list is being read (or waits for its one retry). */
  readonly reading: Set<string>;
  /** Refused with "ring not allowed": offered a meeting from then on. */
  readonly noRing: Set<string>;
  readonly listeners: Set<() => void>;
  /** Grows with every change: a snapshot's identity. */
  version: number;
}

/** One per calls entry (a session): nothing outlives it. */
const bySession = new WeakMap<CallsClient, Surfaces>();

function surfacesOf(calls: CallsClient): Surfaces {
  let surfaces = bySession.get(calls);
  if (surfaces === undefined) {
    surfaces = {
      busy: new Set(),
      notes: new Map(),
      members: new Map(),
      reading: new Set(),
      noRing: new Set(),
      listeners: new Set(),
      version: 0,
    };
    bySession.set(calls, surfaces);
  }
  return surfaces;
}

function changed(surfaces: Surfaces): void {
  surfaces.version += 1;
  for (const listener of [...surfaces.listeners]) listener();
}

export function subscribeSurfaces(calls: CallsClient, listener: () => void): () => void {
  const { listeners } = surfacesOf(calls);
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** Changes whenever anything below may answer differently. */
export function surfacesVersion(calls: CallsClient): number {
  return surfacesOf(calls).version;
}

/** A start or a join is on its way in this conversation. */
export function isBusy(calls: CallsClient, conversationId: string): boolean {
  return surfacesOf(calls).busy.has(normalizeId(conversationId));
}

export function noteOf(calls: CallsClient, conversationId: string): SurfaceNote | undefined {
  return surfacesOf(calls).notes.get(normalizeId(conversationId));
}

export function dismissNote(calls: CallsClient, conversationId: string): void {
  const surfaces = surfacesOf(calls);
  if (surfaces.notes.delete(normalizeId(conversationId))) changed(surfaces);
}

/** The live call of a conversation (ringing or active), if the entry holds one. */
export function liveCallIn(
  calls: readonly CallView[],
  conversationId: string,
): CallView | undefined {
  const id = normalizeId(conversationId);
  return calls.find(
    (call) =>
      call.conversationId !== undefined &&
      normalizeId(call.conversationId) === id &&
      (call.state === 'ringing' || call.state === 'active'),
  );
}

/**
 * Whether a group may be rung by the announced limit, from its member count as last read
 * ({@link readMembers}); `unknown` until it was read.
 */
export function ringVerdict(
  calls: CallsClient,
  conversationId: string,
  limit: number,
): RingVerdict {
  const surfaces = surfacesOf(calls);
  const id = normalizeId(conversationId);
  if (surfaces.noRing.has(id)) return 'no';
  const count = surfaces.members.get(id);
  if (count === undefined) return 'unknown';
  return count <= limit ? 'yes' : 'no';
}

/** How long a failed first read of a group's members waits before its one retry. */
export const MEMBERS_RETRY_MS = 3000;

/**
 * Reads a group's member count unless it is known or being read; `stale` (the store's word that
 * its members changed since) reads it again. A failed re-read keeps the count last read. A failed
 * first read is tried once more after {@link MEMBERS_RETRY_MS}; if that fails too the count stays
 * unknown, so no call is offered (the meeting still is) until the next look.
 */
export function readMembers(
  calls: CallsClient,
  chat: Pick<ChatClient, 'members'>,
  conversationId: string,
  stale: boolean,
): void {
  const surfaces = surfacesOf(calls);
  const id = normalizeId(conversationId);
  if (surfaces.reading.has(id) || (surfaces.members.has(id) && !stale)) return;
  surfaces.reading.add(id);
  const read = (retry: boolean): void => {
    chat.members(id).then(
      (result) => {
        surfaces.reading.delete(id);
        surfaces.members.set(id, result.members.length);
        changed(surfaces);
      },
      () => {
        if (retry && !surfaces.members.has(id)) {
          setTimeout(() => {
            read(false);
          }, MEMBERS_RETRY_MS);
          return;
        }
        surfaces.reading.delete(id);
      },
    );
  };
  read(true);
}

/** What a surface asks of the entry for a conversation. */
export type SurfaceAction =
  | { readonly kind: 'ring' }
  | { readonly kind: 'meeting' }
  | { readonly kind: 'join'; readonly call: CallView }
  | { readonly kind: 'answer'; readonly call: CallView }
  | { readonly kind: 'return'; readonly call: CallView };

/** The actions that take a seat, so that may leave the call this device is in. */
export type AskedAction = Exclude<SurfaceAction, { readonly kind: 'return' }>;

/**
 * Does `action` in `conversationId` unless a request is already on its way there; a call taken
 * goes to the call window, a refusal becomes the conversation's note. In another call the person
 * is asked first (the note `leave`); `confirmed` is their "leave".
 */
export async function act(
  calls: CallsClient,
  conversationId: string,
  action: SurfaceAction,
  confirmed = false,
): Promise<void> {
  if (action.kind === 'return') {
    openCallWindow(action.call);
    return;
  }
  const surfaces = surfacesOf(calls);
  const id = normalizeId(conversationId);
  if (surfaces.busy.has(id)) return;
  surfaces.busy.add(id);
  surfaces.notes.delete(id);
  changed(surfaces);
  // In another call (a surface offers "return" for the one this device is in): a granted seat
  // would leave it.
  const { current } = calls.getState();
  if (!confirmed && current !== null && current.out === undefined) {
    const note = await import('./question/LeaveQuestion.tsx').then(
      ({ LeaveQuestion }): SurfaceNote => ({ kind: 'leave', action, Question: LeaveQuestion }),
      (): SurfaceNote => ({ kind: 'problem', problem: 'network', action: 'start' }),
    );
    surfaces.busy.delete(id);
    surfaces.notes.set(id, note);
    changed(surfaces);
    return;
  }
  let result: CallResult;
  switch (action.kind) {
    case 'ring':
    case 'meeting':
      result = await calls.start(id, action.kind);
      break;
    case 'answer':
      result = await calls.accept(action.call.id);
      break;
    case 'join':
      result = await calls.join(action.call.id);
      break;
  }
  surfaces.busy.delete(id);
  if (result.ok) {
    openCallWindow(result.call);
  } else if (result.problem === 'ring-not-allowed') {
    surfaces.noRing.add(id);
    surfaces.notes.set(id, { kind: 'ring-not-allowed' });
  } else {
    surfaces.notes.set(id, {
      kind: 'problem',
      problem: result.problem,
      action: action.kind === 'ring' || action.kind === 'meeting' ? 'start' : 'join',
    });
  }
  changed(surfaces);
}
