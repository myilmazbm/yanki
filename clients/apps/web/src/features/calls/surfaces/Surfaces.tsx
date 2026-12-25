// The calls in the screens a person already uses (docs/m5-plan.md K8, T11, P10, P14; m5-web-surfaces),
// drawn by the calls chunk into the first load's slots (`../slots.tsx`):
// - `conversation-header`: "call" in a direct conversation and in a group within the announced
//   ring limit, "start a meeting" in every group and channel; while a call is live there "join"
//   ("answer" while it rings for the person, "move here" while another of their devices holds
//   the seat, "return to call" when this device is in it);
// - `conversation-banner`: the "live, join" band above the timeline, and the sentence of a refused
//   start or join (a "ring not allowed" offers a meeting instead); it also draws the question a
//   press of any of these buttons asks while this device is in another call (`./question/`);
// - `call-back`: "call back" on a call card's row.
// Nothing is drawn while the entry says calls are not available (below feature level 5, or the
// node announced no media): the slots stay empty, as they are until this chunk loaded.
//
// Not compiled by the React Compiler: these components read the surfaces' own state (a request in
// flight, a group's member count, a refused start's note) through plain functions of the calls
// entry (`./actions.ts`), and re-render when it changes through `useSyncExternalStore`. The
// compiler takes such a call for a pure function of its arguments and keeps its first answer: the
// header offered no "call" in a group whose member count arrived after the first render (found by
// the real call flows, m5-e2e-calls).
'use no memo';

import type { ConversationView } from '@yanki/core';
import type { Translate } from '@yanki/i18n';
import type { CallProblem, CallsClient, CallsState, CallView } from '@yanki/core/calls';
import { Phone, Video } from 'lucide-react';
import { useCallback, useEffect, useLayoutEffect, useRef, useSyncExternalStore } from 'react';
import { useChatClient, useConversation } from '../../../data/index.ts';
import { Banner, Button, IconButton, useFormatters, useT } from '../../../ui/index.ts';
import type callsCatalog from '../i18n.tr.ts';
import { callsMessages } from '../messages.ts';
import { useCallsSession } from '../session.ts';
import type { CallSlotProps } from '../slots.tsx';
import {
  act,
  dismissNote,
  isBusy,
  liveCallIn,
  noteOf,
  readMembers,
  ringVerdict,
  subscribeSurfaces,
  surfacesVersion,
} from './actions.ts';
import type { SurfaceAction, SurfaceNote } from './actions.ts';

type Words = Translate<typeof callsCatalog>;

interface Live {
  readonly calls: CallsClient;
  readonly state: CallsState;
}

/**
 * The running session's calls entry and its picture, while calls are available; re-renders on a
 * change of the entry and of the surfaces' own state (a request in flight, a note).
 */
function useCalls(): Live | null {
  const calls = useCallsSession()?.calls ?? null;
  const subscribe = useCallback(
    (listener: () => void) => {
      if (calls === null) return () => undefined;
      const offCalls = calls.subscribe(listener);
      const offSurfaces = subscribeSurfaces(calls, listener);
      return () => {
        offCalls();
        offSurfaces();
      };
    },
    [calls],
  );
  const state = useSyncExternalStore(
    subscribe,
    useCallback(() => calls?.getState() ?? null, [calls]),
  );
  useSyncExternalStore(
    subscribe,
    useCallback(() => (calls === null ? 0 : surfacesVersion(calls)), [calls]),
  );
  return calls === null || state?.available !== true ? null : { calls, state };
}

/** What the person can do about the live call of a conversation, if anything. */
function joinAction(call: CallView): SurfaceAction | null {
  if (call.here) return { kind: 'return', call };
  if (call.ringing) return { kind: 'answer', call };
  if (call.canJoin) return { kind: 'join', call };
  return null;
}

function joinLabel(action: SurfaceAction, call: CallView, t: Words): string {
  if (action.kind === 'return') return t('returnToCall');
  if (action.kind === 'answer') return t('answerCall');
  return t(call.elsewhere ? 'joinHere' : 'joinCall');
}

/** Whether a conversation of this kind may be rung, and whether a meeting may start in it. */
function useStarts(
  live: Live | null,
  view: ConversationView | undefined,
): { ring: boolean; meeting: boolean } {
  const chat = useChatClient();
  const calls = live?.calls ?? null;
  const group = calls !== null && view?.type === 'group' && view.archived !== true;
  const id = view?.id ?? '';
  const stale = view?.membersStale === true;
  useEffect(() => {
    if (group) readMembers(calls, chat, id, stale);
  }, [calls, chat, group, id, stale]);
  if (live === null || view?.type === undefined || view.archived === true)
    return { ring: false, meeting: false };
  switch (view.type) {
    case 'dm':
      return { ring: true, meeting: false };
    case 'group':
      return {
        ring: ringVerdict(live.calls, id, live.state.limits?.ringMaxMembers ?? 0) === 'yes',
        meeting: true,
      };
    case 'channel':
      return { ring: false, meeting: true };
  }
}

/** The conversation header's call buttons. */
export function HeaderCalls({ conversationId }: CallSlotProps) {
  const t = useT(callsMessages);
  const live = useCalls();
  const view = useConversation(conversationId);
  const starts = useStarts(live, view);
  if (live === null) return null;
  const { calls, state } = live;
  const busy = isBusy(calls, conversationId);
  const run = (action: SurfaceAction) => () => {
    if (!busy) void act(calls, conversationId, action);
  };
  const call = liveCallIn(state.calls, conversationId);
  if (call !== undefined) {
    const action = joinAction(call);
    return action === null ? null : (
      <Button
        size="sm"
        variant={action.kind === 'return' ? 'secondary' : 'primary'}
        aria-disabled={busy || undefined}
        onClick={run(action)}
      >
        <Phone aria-hidden className="size-(--yk-size-icon-sm)" />
        {joinLabel(action, call, t)}
      </Button>
    );
  }
  return (
    <>
      {starts.ring ? (
        <IconButton
          label={t('startCall')}
          icon={<Phone aria-hidden />}
          size="sm"
          aria-disabled={busy || undefined}
          onClick={run({ kind: 'ring' })}
        />
      ) : null}
      {starts.meeting ? (
        <IconButton
          label={t('startMeeting')}
          icon={<Video aria-hidden />}
          size="sm"
          aria-disabled={busy || undefined}
          onClick={run({ kind: 'meeting' })}
        />
      ) : null}
    </>
  );
}

/**
 * "Call back" on a call card's row (the row draws the slot only on a card it can read of a call,
 * not a meeting): offered where a call may be rung and none is live.
 */
export function CallBack({ conversationId, tabIndex }: CallSlotProps) {
  const t = useT(callsMessages);
  const live = useCalls();
  const view = useConversation(conversationId);
  const starts = useStarts(live, view);
  if (live === null || !starts.ring) return null;
  const { calls, state } = live;
  // Not offered while a call is live there, but its place is kept: the card's row keeps its height,
  // so a card at the end of the list does not move the rows on the screen as a call starts or ends
  // (m5-e2e-calls). Hidden, it is neither seen, nor focused, nor read.
  const hidden = liveCallIn(state.calls, conversationId) !== undefined;
  const busy = isBusy(calls, conversationId);
  return (
    <Button
      size="sm"
      variant="ghost"
      tabIndex={hidden ? -1 : tabIndex}
      aria-disabled={busy || undefined}
      {...(hidden ? { className: 'invisible', 'aria-hidden': true } : {})}
      onClick={() => {
        if (!busy && !hidden) void act(calls, conversationId, { kind: 'ring' });
      }}
    >
      {t('callBack')}
    </Button>
  );
}

function problemText(note: SurfaceNote & { kind: 'problem' }, t: Words): string {
  const start = note.action === 'start';
  const problem: CallProblem = note.problem;
  switch (problem) {
    case 'ended':
      return t('problemEnded');
    case 'not-found':
      return t(start ? 'startNotFound' : 'problemEnded');
    case 'forbidden':
      return t(start ? 'startForbidden' : 'joinForbidden');
    case 'answered-elsewhere':
      return t('outElsewhere');
    case 'full':
      return t('problemFull');
    case 'media-unavailable':
      return t('problemMedia');
    case 'removed':
      return t('problemRemoved');
    case 'network':
      return t('problemNetwork');
    case 'rate-limited':
      return t('problemBusy');
    case 'unavailable':
      return t('problemUnavailable');
    case 'ring-not-allowed':
    case 'failed':
      return t(start ? 'startFailed' : 'joinFailed');
  }
}

/**
 * Above the timeline: the "live, join" band while a call is live in the conversation, and the
 * sentence of a refused start or join. It takes no space when it has nothing to say, and when it
 * comes, goes or changes height the timeline below is scrolled by as much, so the rows on the
 * screen stay where they are.
 */
export function LiveBand({ conversationId }: CallSlotProps) {
  const t = useT(callsMessages);
  const format = useFormatters();
  const live = useCalls();
  const box = useRef<HTMLDivElement>(null);
  // The band's height at the last layout, and the conversation it was measured in: the band stays
  // mounted when the column switches conversation, but the timeline below is a new list then.
  const height = useRef<{ conversationId: string; value: number }>({ conversationId, value: 0 });
  useLayoutEffect(() => {
    const element = box.current;
    if (element === null) return;
    const next = element.offsetHeight;
    const previous = height.current;
    height.current = { conversationId, value: next };
    // Another conversation's band height says nothing about this conversation's list.
    if (previous.conversationId !== conversationId) return;
    const delta = next - previous.value;
    if (delta === 0) return;
    // The timeline is the next element in the conversation's column (shell/ConversationScreen).
    const scroller = element.nextElementSibling?.querySelector<HTMLElement>(
      '[data-virtuoso-scroller]',
    );
    if (scroller === null || scroller === undefined) return;
    // A band that went away made the list taller. A list that is at its end now was clamped there
    // by the browser during layout (or was within the band's height of it, where the list counts
    // as at its end anyway): its rows did not move, and scrolling it back would lift the newest
    // rows off the screen and stop it following new messages.
    if (delta < 0 && scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight <= 1)
      return;
    scroller.scrollTop += delta;
  });

  let band = null;
  let note = null;
  let question = null;
  if (live !== null) {
    const { calls, state } = live;
    const busy = isBusy(calls, conversationId);
    const call = liveCallIn(state.calls, conversationId);
    if (call !== undefined) {
      const action = joinAction(call);
      const since = call.kind === 'meeting' ? call.startedAt : (call.answeredAt ?? call.startedAt);
      const sinceDate = since === undefined ? undefined : new Date(since);
      const time =
        sinceDate === undefined || Number.isNaN(sinceDate.getTime())
          ? undefined
          : sinceDate.toDateString() === new Date().toDateString()
            ? format.time(sinceDate)
            : format.dateTime(sinceDate);
      band = (
        <Banner
          title={t(call.kind === 'meeting' ? 'bandMeeting' : 'bandCall')}
          {...(action === null
            ? {}
            : {
                action: (
                  <Button
                    size="sm"
                    variant={action.kind === 'return' ? 'secondary' : 'primary'}
                    aria-disabled={busy || undefined}
                    onClick={() => {
                      if (!busy) void act(calls, conversationId, action);
                    }}
                  >
                    {joinLabel(action, call, t)}
                  </Button>
                ),
              })}
        >
          {call.here ? t('bandHere') : call.elsewhere ? t('bandElsewhere') : null}
          {time === undefined ? null : (
            <p className="text-sm text-fg-muted">{t('bandSince', { time })}</p>
          )}
        </Banner>
      );
    }
    const refused = noteOf(calls, conversationId);
    if (refused !== undefined) {
      const dismiss = () => {
        dismissNote(calls, conversationId);
      };
      if (refused.kind === 'leave')
        question = (
          <refused.Question
            action={refused.action}
            onStay={dismiss}
            onLeave={() => {
              void act(calls, conversationId, refused.action, true);
            }}
          />
        );
      else
        note =
          refused.kind === 'ring-not-allowed' ? (
            <Banner
              onDismiss={dismiss}
              action={
                <Button
                  size="sm"
                  aria-disabled={busy || undefined}
                  onClick={() => {
                    if (!busy) void act(calls, conversationId, { kind: 'meeting' });
                  }}
                >
                  {t('startMeeting')}
                </Button>
              }
            >
              {t('ringNotAllowed')}
            </Banner>
          ) : (
            <Banner tone="warning" onDismiss={dismiss}>
              {problemText(refused, t)}
            </Banner>
          );
    }
  }
  return (
    // The anchor of the note of a call that is over (`IncomingCallStack`'s `belowHeader`).
    <div ref={box} data-call-band="" className="[anchor-name:--yk-call-banner]">
      {band === null && note === null ? null : (
        <div className="flex flex-col gap-2 border-b border-line p-2">
          {band}
          {note}
        </div>
      )}
      {question}
    </div>
  );
}
