// The ring on the screen (docs/m5-plan.md T13, K8): one box per ringing call in the kit's stack
// (who calls, in which conversation for a group, Answer and Decline), the notes about what happened
// to a ring, and the call window. What the boxes show comes from the calls entry; who makes the
// sound and what the shell, the notification and the title do is the conductor's
// (`conductor.ts`).
import type {
  CallProblem,
  CallsClient,
  CallsState,
  CallView,
  CurrentCall,
} from '@yanki/core/calls';
import { brand } from '@yanki/tokens';
import type { ComponentType } from 'react';
import { useCallback, useEffect, useRef, useState, useSyncExternalStore } from 'react';
import {
  useChatClient,
  useConversation,
  useConversationName,
  useConversationNamer,
  useDirectoryCache,
  useUserName,
} from '../../../data/index.ts';
import { DESKTOP_PRESENCE_EVENT, desktopPresence } from '../../../platform/desktop.ts';
import { loadNotifyPolicy } from '../../../platform/notifyPolicy.ts';
import type { NotifyPolicy } from '../../../platform/notifyPolicy.ts';
import { desktopRing, desktopRingEnd, onDesktopCall } from '../../../platform/desktopCall.ts';
import { announce, Button, useT } from '../../../ui/index.ts';
import {
  IncomingCallBox,
  IncomingCallNote,
  IncomingCallStack,
  isIncomingCallShortcut,
} from '../../../ui/call/IncomingCall.tsx';
import { callMessages } from '../../../ui/call/messages.ts';
import type { DroppedNoteProps } from '../dropped/DroppedNote.tsx';
import { callsMessages } from '../messages.ts';
import { onCloseNotices } from '../session.ts';
import type { CallsContext } from '../session.ts';
import { CallWindowHost, openCallWindow } from '../window.tsx';
import { RingConductor } from './conductor.ts';
import type { RingNames, RingTexts, RingUiState, ShellRing } from './conductor.ts';
import { NAME_WAIT_MS, nameWithin } from './names.ts';
import { showNotice } from './notices.ts';
import type { MeetingStartsProps } from './starts/MeetingStarts.tsx';
import { createTitleMark } from './title.ts';
import { RingTone } from './tone.ts';

/** The person sees the page: visible and focused (inside the desktop shell: its word). */
function pageSeen(): boolean {
  if (document.visibilityState !== 'visible') return false;
  return desktopPresence() ?? document.hasFocus();
}

function onSeenChange(listener: () => void): () => void {
  document.addEventListener('visibilitychange', listener);
  window.addEventListener('focus', listener);
  window.addEventListener('blur', listener);
  window.addEventListener(DESKTOP_PRESENCE_EVENT, listener);
  return () => {
    document.removeEventListener('visibilitychange', listener);
    window.removeEventListener('focus', listener);
    window.removeEventListener('blur', listener);
    window.removeEventListener(DESKTOP_PRESENCE_EVENT, listener);
  };
}

const browserShell: ShellRing = {
  ring: desktopRing,
  end: desktopRingEnd,
  events: onDesktopCall,
};

/** What the layer uses beyond the entry; a test gives its own. */
export interface RingEnvironment {
  readonly shell: ShellRing;
  readonly tone: { start(): void; stop(): void };
  readonly show: typeof showNotice;
  /** The person's notification choice (`platform/notifyPolicy.ts`). */
  readonly policy: () => Promise<NotifyPolicy>;
  readonly seen: () => boolean;
  readonly onSeenChange: (listener: () => void) => () => void;
}

/** The browser's: the desktop shell's ring, Web Audio, the application's notification path. */
export function browserEnvironment(): RingEnvironment {
  return {
    shell: browserShell,
    tone: new RingTone(),
    show: showNotice,
    policy: loadNotifyPolicy,
    seen: pageSeen,
    onSeenChange,
  };
}

const NO_STATE: RingUiState = { busy: new Set(), notes: [] };
const noSubscribe = (): (() => void) => () => undefined;

function problemKey(
  problem: CallProblem,
):
  | 'problemEnded'
  | 'problemElsewhere'
  | 'problemFull'
  | 'problemMedia'
  | 'problemRemoved'
  | 'problemNetwork'
  | 'problemBusy'
  | 'problemUnavailable'
  | 'problemFailed' {
  switch (problem) {
    case 'ended':
    case 'not-found':
      return 'problemEnded';
    case 'answered-elsewhere':
      return 'problemElsewhere';
    case 'full':
      return 'problemFull';
    case 'media-unavailable':
      return 'problemMedia';
    case 'removed':
      return 'problemRemoved';
    case 'network':
      return 'problemNetwork';
    case 'rate-limited':
      return 'problemBusy';
    case 'unavailable':
      return 'problemUnavailable';
    case 'forbidden':
    case 'ring-not-allowed':
    case 'failed':
      return 'problemFailed';
  }
}

/** Finds an open modal dialog (not a call box): it keeps the focus, so the key must close it. */
function openModal(): HTMLElement | null {
  return document.querySelector<HTMLElement>(
    '[role="dialog"][data-state="open"]:not([data-incoming-call])',
  );
}

interface RingLayerProps {
  readonly calls: CallsClient;
  readonly context: CallsContext;
  readonly environment: RingEnvironment;
}

/**
 * The rings and the call window, and beside them the notification of a meeting that starts, which
 * rings nobody (`starts/`): a lazy chunk, loaded once calls run. It is tried again with each change
 * of the calls until it is here (a start that found it missing is announced once it is: the entry
 * still holds the call).
 */
export function RingLayer(props: RingLayerProps) {
  const { calls } = props;
  const [MeetingStarts, setMeetingStarts] = useState<ComponentType<MeetingStartsProps> | null>(
    null,
  );
  useEffect(() => {
    if (MeetingStarts !== null) return undefined;
    const load = (): void => {
      void import('./starts/MeetingStarts.tsx').then(
        (module) => {
          setMeetingStarts(() => module.MeetingStarts);
        },
        () => undefined,
      );
    };
    load();
    return calls.subscribe(load);
  }, [calls, MeetingStarts]);
  return (
    <>
      <Rings {...props} />
      {MeetingStarts === null ? null : (
        <MeetingStarts {...props} nameWithin={nameWithin} onCloseNotices={onCloseNotices} />
      )}
    </>
  );
}

/**
 * The call window, or, after a seat lost with the connection while the call goes on
 * (`CurrentCall.out` "dropped"), the note with the way back in its place: a lazy chunk, loaded while
 * a call runs and tried again with each change of the call. Until it is here the window's own note
 * says the same sentence. The window leaves the page for it, so joining again starts with a new
 * one: no device open.
 */
function CallPlace({
  calls,
  current,
  report,
}: {
  readonly calls: CallsClient;
  readonly current: CurrentCall;
  readonly report: CallsContext['report'];
}) {
  const [Dropped, setDropped] = useState<ComponentType<DroppedNoteProps> | null>(null);
  useEffect(() => {
    if (Dropped !== null) return;
    void import('../dropped/DroppedNote.tsx').then(
      (module) => {
        setDropped(() => module.DroppedNote);
      },
      () => undefined,
    );
  }, [current, Dropped]);
  if (current.out !== 'dropped' || Dropped === null)
    return <CallWindowHost calls={calls} current={current} report={report} />;
  return (
    <Dropped
      key={current.call.id}
      calls={calls}
      current={current}
      Note={IncomingCallNote}
      words={callsMessages}
      open={openCallWindow}
    />
  );
}

function Rings({ calls, context, environment }: RingLayerProps) {
  const t = useT(callsMessages);
  const kit = useT(callMessages);
  const client = useChatClient();
  const directory = useDirectoryCache();
  const namer = useConversationNamer();
  const subscribe = useCallback((listener: () => void) => calls.subscribe(listener), [calls]);
  const read = useCallback(() => calls.getState(), [calls]);
  const state: CallsState = useSyncExternalStore(subscribe, read);

  // What the conductor reads when it decides (the language may change during a ring).
  const live = useRef({ t, kit, namer });
  useEffect(() => {
    live.current = { t, kit, namer };
  }, [t, kit, namer]);

  const [conductor, setConductor] = useState<RingConductor | null>(null);
  useEffect(() => {
    const selfId = (): string | null => client.store.getState().userId;
    // Loaded once (its code is a lazy chunk of the settings); notifications wait for it.
    const policy = environment.policy();
    let known: NotifyPolicy | null = null;
    void policy.then((loaded) => {
      known = loaded;
    });
    // Until the choice is known nothing personal is written (the title's mark and the shell's
    // notification included).
    const hidden = (): boolean => known === null || known.content(selfId()) === 'hidden';
    const policyWithin = (ms: number): Promise<void> =>
      known !== null
        ? Promise.resolve()
        : new Promise((resolve) => {
            const timer = setTimeout(resolve, ms);
            void policy.then(() => {
              clearTimeout(timer);
              resolve();
            });
          });
    const viewOf = (conversationId: string) =>
      client.store.getState().conversations.find((view) => view.id === conversationId);
    const texts = (): RingTexts => {
      const { t: words, kit: kitWords } = live.current;
      const caller = (names: RingNames): string => names.caller ?? words('someone');
      return {
        // The shell's Windows notification follows the person's content choice like the page's.
        shell: (names) => ({
          ...(hidden()
            ? { title: brand.name, body: words('ringNoticeHiddenBody') }
            : {
                title: words('ringNoticeTitle', { name: caller(names) }),
                body:
                  names.conversation === undefined
                    ? words('ringNoticeBody')
                    : words('ringNoticeGroupBody', { conversation: names.conversation }),
              }),
          answer: kitWords('answer'),
          decline: kitWords('decline'),
        }),
        ringNotice: (names) =>
          hidden()
            ? { title: brand.name, body: words('ringNoticeHiddenBody') }
            : {
                title: words('ringNoticeTitle', { name: caller(names) }),
                body:
                  names.conversation === undefined
                    ? words('ringNoticeBody')
                    : words('ringNoticeGroupBody', { conversation: names.conversation }),
              },
        missedNotice: (names) =>
          hidden()
            ? { title: brand.name, body: words('missedNoticeHiddenBody') }
            : {
                title: words('missedNoticeTitle'),
                body:
                  names.conversation === undefined
                    ? words('missedNoticeBody', { name: caller(names) })
                    : words('missedNoticeGroupBody', {
                        name: caller(names),
                        conversation: names.conversation,
                      }),
              },
        title: (names) =>
          names?.caller === undefined || hidden()
            ? words('ringTitleUnknown')
            : words('ringTitle', { name: names.caller }),
        answeredElsewhere: words('answeredElsewhere'),
        problem: (problem, action) => {
          if (action === 'decline') {
            // A decline that found the call over changed nothing worth saying.
            return problem === 'network' || problem === 'rate-limited' || problem === 'failed'
              ? words('declineFailed')
              : null;
          }
          return words(problemKey(problem));
        },
      };
    };
    const next = new RingConductor({
      calls,
      shell: environment.shell,
      tone: environment.tone,
      show: async (notice) => environment.show(await policy, selfId(), notice),
      seen: environment.seen,
      onSeenChange: environment.onSeenChange,
      names: async (call: CallView): Promise<RingNames> => {
        // The person's choice is waited for within the same bound (a ring that comes right after
        // the start is not told generically for want of it).
        const [caller] = await Promise.all([
          nameWithin(directory, call.startedBy),
          policyWithin(NAME_WAIT_MS),
        ]);
        const view = call.conversationId === undefined ? undefined : viewOf(call.conversationId);
        const conversation =
          call.kind === 'group' && view !== undefined
            ? live.current.namer(view, caller ?? '')
            : undefined;
        return { caller, conversation };
      },
      conversation: (conversationId) => {
        const view = viewOf(conversationId);
        return view === undefined
          ? undefined
          : { muted: view.muted === true, notifyLevel: view.notifyLevel ?? 'all' };
      },
      texts,
      title: createTitleMark(),
      announce,
      focusPage: () => {
        window.focus();
      },
      openConversation: (conversationId) => {
        void context.router.navigate({ to: '/chat/$conversationId', params: { conversationId } });
      },
      onAnswered: openCallWindow,
    });
    next.start();
    const offClose = onCloseNotices(() => {
      next.closeNotices();
    });
    setConductor(next);
    return () => {
      offClose();
      next.dispose();
    };
  }, [calls, client, directory, context, environment]);

  const ui = useSyncExternalStore(
    conductor?.subscribe ?? noSubscribe,
    conductor?.getState ?? (() => NO_STATE),
  );

  // The key that moves focus to a box cannot leave an open modal dialog (it keeps the focus): the
  // key closes that dialog first, then the focus goes to the first box's Answer.
  const ringing = state.ringing.length > 0;
  useEffect(() => {
    if (!ringing) return undefined;
    const onKey = (event: KeyboardEvent): void => {
      if (event.defaultPrevented || !isIncomingCallShortcut(event)) return;
      const modal = openModal();
      if (modal === null) return;
      event.preventDefault();
      event.stopPropagation();
      modal.dispatchEvent(
        new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }),
      );
      // After the dialog has put the focus back where it came from.
      setTimeout(() => {
        setTimeout(() => {
          document
            .querySelector<HTMLElement>('[data-incoming-call] [data-incoming-call-primary]')
            ?.focus();
        }, 0);
      }, 0);
    };
    document.addEventListener('keydown', onKey, true);
    return () => {
      document.removeEventListener('keydown', onKey, true);
    };
  }, [ringing]);

  const busy = ui.busy;
  const notes = ui.notes;
  const current = state.current;
  if (state.ringing.length === 0 && notes.length === 0 && current === null) return null;
  // Nothing rings: notes and the small call window stand clear of the header's buttons.
  return (
    <IncomingCallStack {...(ringing ? {} : { label: t('callsRegion') })} belowHeader={!ringing}>
      {notes.map((note) => (
        <IncomingCallNote
          key={note.id}
          actions={
            <Button
              size="sm"
              variant="ghost"
              onClick={() => {
                conductor?.dismissNote(note.id);
              }}
            >
              {t('close')}
            </Button>
          }
        >
          {note.text}
        </IncomingCallNote>
      ))}
      {state.ringing.map((call) => (
        <RingBox
          key={call.id}
          call={call}
          busy={busy.has(call.id)}
          onAnswer={() => void conductor?.answer(call.id)}
          onDecline={() => void conductor?.decline(call.id)}
        />
      ))}
      {current === null ? null : (
        <CallPlace calls={calls} current={current} report={context.report} />
      )}
    </IncomingCallStack>
  );
}

function RingBox({
  call,
  busy,
  onAnswer,
  onDecline,
}: {
  readonly call: CallView;
  readonly busy: boolean;
  readonly onAnswer: () => void;
  readonly onDecline: () => void;
}) {
  const caller = useUserName(call.startedBy);
  const view = useConversation(call.kind === 'group' ? call.conversationId : undefined);
  const conversation = useConversationName(view);
  const group = call.kind === 'group' && view !== undefined;
  return (
    <IncomingCallBox
      callerName={caller}
      {...(group ? { conversationName: conversation } : {})}
      quiet={call.silent}
      busy={busy}
      onAnswer={onAnswer}
      onDecline={onDecline}
    />
  );
}
