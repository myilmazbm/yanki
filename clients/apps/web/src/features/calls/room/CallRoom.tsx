// The call window (docs/m5-plan.md T13, K6, K7, T14 (f)): a lazy chunk of its own, loaded with
// the media chunk when a call opens (`frame.tsx`). It holds this call's media session (one per
// call: `callMedia.ts` over the library, `media.ts`) attached to the entry as its media port, and
// draws:
// - the check before joining (devices, the microphone's level, the camera's preview, the camera on
//   or off) before a meeting and before a live call joined from the band, unless the person turned
//   it off. A call that rang (started with "call", or answered) is joined at once with the
//   microphone on and the camera off on the remembered devices; a device problem is said in the
//   window and does not hold the join (P40 c);
// - the call: a tile per person (the kit's; initials and name without a camera), the speaking
//   ring, this device's own preview, the call's length (from the entry's `beganAt`, worked out
//   from the server's time, counted on the monotonic clock: a wrong wall clock does not change
//   it, P40 b), the microphone and
//   camera as they really are (a host's mute shows as off; the person turns it on again), a device
//   that failed in a sentence, Leave, and End for everyone when the entry allows it (asked once);
// - minimised to the kit's strip (navigating elsewhere in the application minimises it; the call
//   goes on), restored by the strip's button;
// - when this device is out of the call, why in a sentence; the window closes.
// "Reconnecting" is the entry's (`locating`) or the library's own state, never a guess. The window
// takes the focus only when the person opened the call (`opened`); every path that starts, joins
// or answers a call calls `openCallWindow` for it (a call that reaches the window otherwise starts
// minimised, and never while the check waits for the person).
//
// Seams for m5-web-meeting: `CallStage` draws the small call's tiles (the grid and the speaker
// view replace it for a meeting); the session exposes each person's camera, screen and speaking
// state (`RemoteView`), `attachVideo('<identity>:screen', element)` for a shared screen, and
// `self.canPublish` (a webinar's viewer: the session captures and publishes nothing for it and the
// toggles say why; given the right on the live connection the person turns them on). Screen
// sharing and host controls attach to the `controls` row (`CallControlsRow`'s `extra`).
import type { CallsClient, CurrentCall } from '@yanki/core/calls';
import { useRouter } from '@tanstack/react-router';
import { Minimize2 } from 'lucide-react';
import { Suspense, useEffect, useRef, useState, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';
import { createPortal } from 'react-dom';
import {
  useConversation,
  useConversationName,
  useSelfId,
  useUserName,
} from '../../../data/index.ts';
import { getConnectionState } from '../../../platform/connection.ts';
import { desktopShell } from '../../../platform/desktopCall.ts';
import { lazyPart } from '../../../shell/lazyPart.ts';
import { PartBoundary } from '../../../shell/PartBoundary.tsx';
import {
  announce,
  Button,
  cx,
  Dialog,
  IconButton,
  Menu,
  MenuSeparator,
  useT,
} from '../../../ui/index.ts';
import { Switch } from '../../../ui/Switch.tsx';
import { CallAction, CallToggle } from '../../../ui/call/CallControls.tsx';
import { CallStrip } from '../../../ui/call/CallStrip.tsx';
import { DeviceMenuGroup, DeviceSelect, LevelMeter } from '../../../ui/call/DeviceSelect.tsx';
import { IncomingCallNote } from '../../../ui/call/IncomingCall.tsx';
import { VideoTile } from '../../../ui/call/VideoTile.tsx';
import type { MeetingRoomProps } from '../meeting/Meeting.tsx';
import { callsMessages } from '../messages.ts';
import type { CallReport, CallWindowProps } from '../window.tsx';
import type { CallMediaSession, MediaSnapshot, RemoteView } from './callMedia.ts';
import {
  deviceProblem,
  endedFailure,
  listDevices,
  NO_DEVICES,
  openFailure,
  permissionOf,
  presentDevice,
  readDevicePrefs,
  speakerChoice,
  wasTaken,
  writeDevicePrefs,
} from './devices.ts';
import type { DeviceKind, DeviceLists, DevicePrefs, DeviceProblem } from './devices.ts';
import { outText } from './frame.tsx';
import { createCallMedia } from './media.ts';
import { roomMessages } from './messages.ts';
import './room.css';

/** The part of the router the window follows: a change of the location minimises it. */
interface RouterHistory {
  readonly history: { subscribe(listener: () => void): () => void };
}

/**
 * The small call's layout holds this many people (this device included); a call with more, and
 * every meeting, is drawn by the meeting's views (m5-web-meeting), a lazy chunk of their own.
 */
export const SMALL_CALL_MAX = 4;

const meetingPart = lazyPart<MeetingRoomProps>('Meeting', () =>
  import('../meeting/Meeting.tsx').then((module) => module.MeetingRoom),
);

/**
 * A webinar's viewer (P28): on a live connection the server's right says it (a co-host demoted or
 * a viewer promoted there); before it, the role the call was read with.
 */
function isViewer(current: CurrentCall, snapshot: MediaSnapshot): boolean {
  const live = snapshot.phase === 'connected' || snapshot.phase === 'signal-lost';
  return live ? !snapshot.self.canPublish : current.call.role === 'viewer';
}

/** A note that says why the device is out of the call closes by itself after this. */
const OUT_NOTE_MS = 10_000;

/** The element the others' audio plays from: out of the layout, one for the page. */
function audioHost(): HTMLElement {
  let host = document.querySelector<HTMLElement>('[data-call-audio]');
  if (host === null) {
    host = document.createElement('div');
    host.setAttribute('data-call-audio', '');
    host.hidden = true;
    document.body.append(host);
  }
  return host;
}

/** A call's media session, held for the window(s) that show the call. */
interface HeldMedia {
  readonly calls: CallsClient;
  readonly callId: string;
  readonly session: CallMediaSession;
  readonly detach: () => void;
  users: number;
}

const heldMedia = new Set<HeldMedia>();

function newMediaSession(calls: CallsClient, report: CallReport | undefined): CallMediaSession {
  const inShell = desktopShell() !== null;
  return createCallMedia({
    nodeAway: () => getConnectionState() !== 'online',
    signal: (signal) => {
      calls.mediaSignal(signal);
    },
    classify: async (error, kind) => deviceProblem(error, await permissionOf(kind), inShell),
    listed: async (kind, deviceId) => (await listDevices())[kind].some((d) => d.id === deviceId),
    openFailed: (kind, error) => {
      report?.(openFailure(kind, error), { device: kind });
    },
    trackEnded: (kind, track) => {
      void wasTaken(kind, track).then((taken) => {
        if (taken) report?.(endedFailure(kind), { device: kind });
      });
    },
    audio: {
      add: (element) => {
        audioHost().append(element);
      },
      remove: (element) => {
        element.remove();
      },
    },
  });
}

/**
 * The call's one media session. A window mounted again for the same call (React's strict mode in
 * development mounts every effect twice; a remount in the same task) takes the session it had
 * instead of a new one, so the connection is not made twice. The last window to let go releases
 * it once the task's work is done. (A later window with a new session gets a fresh pair from the
 * entry: a port attached after the pair went to another port is given one.)
 */
function holdMedia(calls: CallsClient, callId: string, report: CallReport | undefined): HeldMedia {
  for (const held of heldMedia)
    if (held.calls === calls && held.callId === callId) {
      held.users += 1;
      return held;
    }
  const session = newMediaSession(calls, report);
  const held: HeldMedia = {
    calls,
    callId,
    session,
    detach: calls.attachMedia(session.port),
    users: 1,
  };
  heldMedia.add(held);
  return held;
}

function letGoMedia(held: HeldMedia): void {
  held.users -= 1;
  queueMicrotask(() => {
    if (held.users > 0 || !heldMedia.delete(held)) return;
    held.detach();
    held.session.dispose();
  });
}

export function CallRoom({ calls, current, opened, report }: CallWindowProps) {
  const [media, setMedia] = useState<CallMediaSession | null>(null);
  const callId = current.call.id;

  // One media session per call, attached to the entry as its port; released with the window.
  // The meeting's views are fetched now, with the window: a call that outgrows the small layout
  // later does not import them in the middle of the call.
  useEffect(() => {
    void meetingPart.preload();
    const held = holdMedia(calls, callId, report);
    let live = true;
    queueMicrotask(() => {
      if (live) setMedia(held.session);
    });
    return () => {
      live = false;
      letGoMedia(held);
    };
  }, [calls, callId, report]);

  // Out of the call (the entry has released the media already): every device here goes too.
  const out = current.out !== undefined;
  useEffect(() => {
    if (out) media?.port.disconnect();
  }, [media, out]);

  if (media === null) return null;
  if (current.out !== undefined) return <OutNote calls={calls} current={current} />;
  return <InCall calls={calls} current={current} opened={opened} media={media} />;
}

function useSnapshot(media: CallMediaSession): MediaSnapshot {
  return useSyncExternalStore(media.subscribe, media.getSnapshot);
}

function useCallTitle(current: CurrentCall): string {
  const t = useT(callsMessages);
  const view = useConversation(current.call.conversationId);
  const name = useConversationName(view);
  return (
    current.call.title ?? (current.call.conversationId === undefined ? t('untitledCall') : name)
  );
}

/** Why this device is out of the call; closes by itself. */
function OutNote({
  calls,
  current,
}: {
  readonly calls: CallsClient;
  readonly current: CurrentCall;
}) {
  const t = useT(callsMessages);
  const title = useCallTitle(current);
  const text = t(outText(current.out ?? 'ended'));
  useEffect(() => {
    announce(text, 'polite');
    const timer = setTimeout(() => {
      calls.dismiss();
    }, OUT_NOTE_MS);
    return () => {
      clearTimeout(timer);
    };
  }, [calls, text]);
  return (
    <IncomingCallNote
      title={title}
      actions={
        <Button
          size="sm"
          onClick={() => {
            calls.dismiss();
          }}
        >
          {t('dismiss')}
        </Button>
      }
    >
      {text}
    </IncomingCallNote>
  );
}

/** The devices the browser lists, again whenever they change. */
function useDevices(permissionsAsked: unknown): DeviceLists {
  const [lists, setLists] = useState<DeviceLists>(NO_DEVICES);
  useEffect(() => {
    let live = true;
    const read = (): void => {
      void listDevices().then((found) => {
        if (live) setLists(found);
      });
    };
    read();
    const media = navigator.mediaDevices as MediaDevices | undefined;
    media?.addEventListener('devicechange', read);
    return () => {
      live = false;
      media?.removeEventListener('devicechange', read);
    };
  }, [permissionsAsked]);
  return lists;
}

/**
 * `m:ss` or `h:mm:ss` since `beganAt` (the entry's monotonic clock, `performance.now()`), ticking
 * every second.
 */
function useDuration(beganAt: number | undefined): string | undefined {
  const [now, setNow] = useState(() => performance.now());
  useEffect(() => {
    if (beganAt === undefined) return undefined;
    const timer = setInterval(() => {
      setNow(performance.now());
    }, 1_000);
    return () => {
      clearInterval(timer);
    };
  }, [beganAt]);
  if (beganAt === undefined) return undefined;
  const seconds = Math.max(0, Math.floor((now - beganAt) / 1_000));
  const h = Math.floor(seconds / 3_600);
  const m = Math.floor((seconds % 3_600) / 60);
  const s = seconds % 60;
  const two = (n: number): string => n.toString().padStart(2, '0');
  return h > 0 ? `${h.toString()}:${two(m)}:${two(s)}` : `${m.toString()}:${two(s)}`;
}

/**
 * `HERE_KEY` and `RESUMED_KEY` of `../root.tsx`, written out: the window's chunk imports nothing
 * more from the calls chunk. In the tab's session storage, so a reload finds them and another tab
 * does not; `HERE_KEY` holds `{ id, at, joined, mic }` (the call, when the page went, whether the
 * person was past the check, and whether the microphone was on then), and `RESUMED_KEY` the same
 * once the reloaded tab took its seat back.
 */
const HERE_KEY = 'yanki.call.here';
const RESUMED_KEY = 'yanki.call.resumed';

/**
 * What this window takes back of the call its tab's page left by a reload (P52 a), never more open
 * than it was: whether the person had joined (a key that does not say, an older page's, counts as
 * not joined: the check is shown), and whether the microphone was on (not said: off). `null` when
 * this is no take-back.
 */
function resumedCall(callId: string): { readonly joined: boolean; readonly mic: boolean } | null {
  const raw = tabStore((store) => store.getItem(RESUMED_KEY));
  if (raw === undefined || raw === null) return null;
  try {
    const left: unknown = JSON.parse(raw);
    if (typeof left !== 'object' || left === null || !('id' in left) || left.id !== callId)
      return null;
    const { joined, mic } = left as { joined?: unknown; mic?: unknown };
    return { joined: joined === true, mic: mic === true };
  } catch {
    return null;
  }
}

/** The tab's session storage, where the browser allows it (a refusal changes nothing else). */
function tabStore<T>(act: (store: Storage) => T): T | undefined {
  try {
    return act(window.sessionStorage);
  } catch {
    return undefined;
  }
}

function InCall({
  calls,
  current,
  opened,
  media,
}: CallWindowProps & { readonly media: CallMediaSession }) {
  // Not compiled, as it always ran (the React Compiler used to give this component up by itself):
  // compiled it adds 1.2 kB to the window's chunk.
  'use no memo';
  const t = useT(roomMessages);
  const snapshot = useSnapshot(media);
  const title = useCallTitle(current);
  const call = current.call;
  const [prefs, setPrefs] = useState<DevicePrefs>(readDevicePrefs);
  // A call that rang (the person started it with "call", or answered it) is joined at once with
  // the microphone on and the camera off; the check is for a meeting and a live call joined from
  // the band, unless the person turned it off (P40 c). So is a call this tab takes back after a
  // reload (`../root.tsx`): the person was in it a moment ago, and the microphone comes back as the
  // page left it, never more open (P52 a). A page reloaded on the check shows the check again, also
  // when the person had just turned the check off there: nothing is published before Join.
  const [resumed] = useState(() => resumedCall(call.id));
  const rang = current.via === 'ring' || current.via === 'answer' || resumed?.joined === true;
  const [check] = useState(() => !rang && (resumed !== null || readDevicePrefs().check));
  // A page that goes away while this window is open leaves the call's id, the moment, whether the
  // person had joined and the microphone in the tab's session storage, and only then: a reload takes
  // the seat back (`../root.tsx`), while a tab duplicated or restored later finds no key, or an old
  // one. A page brought back from the browser's page cache is still in the call and needs no key. The
  // state is read at `beforeunload` (anew each time: the page may have stayed after one), or at `pagehide`
  // without it: these listeners come before the media library's (it adds its own when it connects),
  // which lets the room go on its way out.
  useEffect(() => {
    tabStore((store) => {
      store.removeItem(RESUMED_KEY);
    });
    let left: MediaSnapshot | undefined;
    const going = (): void => {
      left = media.getSnapshot();
    };
    const leaving = (): void => {
      const { joined, self } = left ?? media.getSnapshot();
      tabStore((store) => {
        store.setItem(
          HERE_KEY,
          JSON.stringify({ id: call.id, at: Date.now(), joined, mic: self.micOn }),
        );
      });
    };
    const back = (event: PageTransitionEvent): void => {
      left = undefined;
      if (event.persisted)
        tabStore((store) => {
          store.removeItem(HERE_KEY);
        });
    };
    addEventListener('beforeunload', going);
    addEventListener('pagehide', leaving);
    addEventListener('pageshow', back);
    return () => {
      removeEventListener('beforeunload', going);
      removeEventListener('pagehide', leaving);
      removeEventListener('pageshow', back);
      tabStore((store) => {
        store.removeItem(HERE_KEY);
      });
    };
  }, [call.id, media]);
  // A call that reaches the window without the person opening it starts minimised, unless the
  // check before joining waits for them (minimised it would sit unheard behind the strip).
  const [minimised, setMinimised] = useState(opened === 0 && !check);
  const panel = useRef<HTMLElement>(null);

  // The devices are opened once, on the remembered choice; without the check the call is joined
  // at once (the tracks are published as they open; a device that fails is said, the join stays).
  const started = useRef(false);
  useEffect(() => {
    if (started.current) return;
    started.current = true;
    const choice = readDevicePrefs();
    if (!check) media.join();
    // A webinar's viewer opens no device (m5-web-meeting); the remembered ones are known for later.
    const viewer = current.call.role === 'viewer';
    void media.prepare({
      ...choice,
      cameraOn: choice.cameraOn && !rang && !viewer,
      microphoneOn: resumed?.mic !== false && !viewer,
    });
    // The remembered speaker, when it is still there, is the call's output.
    if (choice.speaker !== undefined && speakerChoice())
      void listDevices().then((found) => {
        const speaker = presentDevice(found.speaker, choice.speaker);
        if (speaker !== undefined) void media.chooseDevice('speaker', speaker);
      });
  }, [media, rang, check, resumed, current.call.role]);

  // The call's start comes with a read over HTTP (a hint does not carry it); once the call is
  // answered its length counts from the answer.
  const unread =
    current.beganAt === undefined || (call.state === 'active' && call.answeredAt === undefined);
  useEffect(() => {
    if (unread) void calls.read(call.id);
  }, [calls, call.id, unread]);
  const duration = useDuration(current.beganAt);

  // The person opened the call (answered, joined, started): the window comes up with the focus.
  const [seenOpened, setSeenOpened] = useState(opened);
  if (seenOpened !== opened) {
    setSeenOpened(opened);
    if (opened > 0) setMinimised(false);
  }
  useEffect(() => {
    if (opened === 0) return;
    requestAnimationFrame(() => {
      panel.current?.focus();
    });
  }, [opened]);

  // Navigating elsewhere in the application minimises the window; the call goes on.
  const router = useRouter({ warn: false }) as RouterHistory | undefined;
  useEffect(
    () =>
      router?.history.subscribe(() => {
        setMinimised(true);
      }),
    [router],
  );

  // Escape inside the window minimises it.
  useEffect(() => {
    if (minimised) return undefined;
    const onKey = (event: KeyboardEvent): void => {
      if (event.key !== 'Escape' || event.defaultPrevented) return;
      if (!(event.target instanceof Node) || panel.current?.contains(event.target) !== true) return;
      event.preventDefault();
      setMinimised(true);
    };
    document.addEventListener('keydown', onKey);
    return () => {
      document.removeEventListener('keydown', onKey);
    };
  }, [minimised]);

  // A 1:1 call (P48): the other person's connection went (the media server says so; their seat waits
  // 45 s for them): said in words while this device is connected, gone when they are back. The
  // other person is the one this page saw in the room, or, for the person who answered, the caller
  // (whose connection may have gone while it still rang: the answer then finds nobody in the room).
  const other = snapshot.remotes.at(0)?.identity;
  const [seenOther, setSeenOther] = useState<string | undefined>(undefined);
  if (call.kind === 'direct' && other !== undefined && other !== seenOther) setSeenOther(other);
  const otherId =
    seenOther ??
    (call.kind === 'direct' && !call.startedByMe && call.state === 'active'
      ? call.startedBy
      : undefined);
  const otherName = useUserName(otherId);
  const dropped =
    otherId !== undefined && snapshot.phase === 'connected' && snapshot.remotes.length === 0
      ? otherName
      : undefined;

  const viewer = isViewer(current, snapshot);
  // The meeting's views once the call is a meeting or outgrew the small layout (they stay then).
  const [large, setLarge] = useState(false);
  if (!large && (call.kind === 'meeting' || snapshot.remotes.length + 1 > SMALL_CALL_MAX))
    setLarge(true);

  const { micOn, cameraOn, micProblem, cameraProblem } = snapshot.self;
  // Turned on, or refused: what the browser shows may have changed.
  const lists = useDevices([micOn, cameraOn, micProblem, cameraProblem].join());
  const choose = (kind: DeviceKind, id: string): void => {
    setPrefs(writeDevicePrefs({ [kind]: id }));
    void media.chooseDevice(kind, id);
  };

  // "Reconnecting" while the library resumes or rejoins, and while the entry asks where the call
  // is after this connection was gone ("dropped": the server dropped it, the join failed or timed
  // out, the library gave up; the entry keeps asking until it places a pair or the call is out);
  // not flickering with each request. "Lost" when another device took the seat ("failed": the
  // entry reads the call, and the window says why it is out).
  const reconnecting =
    current.locating ||
    snapshot.phase === 'signal-lost' ||
    snapshot.phase === 'reconnecting' ||
    snapshot.phase === 'dropped';
  const lost = !reconnecting && snapshot.phase === 'failed';
  const status = reconnecting
    ? t('reconnecting')
    : lost
      ? t('connectionLost')
      : snapshot.phase === 'connecting' || snapshot.phase === 'idle'
        ? t('connecting')
        : duration;

  if (minimised)
    return (
      <div data-call-window="minimised">
        <MiniStrip
          meeting={call.kind === 'meeting'}
          snapshot={snapshot}
          joined={snapshot.joined}
          duration={status}
          onRestore={() => {
            setMinimised(false);
            requestAnimationFrame(() => {
              panel.current?.focus();
            });
          }}
        />
      </div>
    );

  const checking = !snapshot.joined;
  const controls = (extra: ReactNode): ReactNode => (
    <CallControlsRow
      calls={calls}
      current={current}
      media={media}
      snapshot={snapshot}
      lists={lists}
      prefs={prefs}
      onChoose={choose}
      viewer={viewer}
      extra={extra}
    />
  );
  const Meeting = meetingPart.Component;
  return createPortal(
    <section
      ref={panel}
      tabIndex={-1}
      aria-label={t('windowLabel', { name: title })}
      data-call-window={checking ? 'check' : 'call'}
      className="yc:fixed yc:inset-2 yc:z-(--yk-z-dialog) yc:flex yc:flex-col yc:gap-3 yc:overflow-hidden yc:rounded-lg yc:border yc:border-line yc:bg-raised yc:p-3 yc:text-fg yc:shadow-dialog yc:outline-none yc:sm:inset-6"
    >
      <header className="yc:flex yc:items-center yc:gap-3">
        <h2 className="yc:min-w-0 yc:flex-1 yc:truncate yc:text-lg yc:font-semibold">
          {checking ? t('checkTitle') : title}
        </h2>
        {/* The connection's state is announced; the ticking length is not. */}
        <span
          role="status"
          className={cx(
            'yc:text-sm',
            reconnecting || lost ? 'yc:text-danger-fg' : 'yc:text-fg-muted',
          )}
        >
          {status === duration ? null : status}
        </span>
        {status === duration && duration !== undefined ? (
          <span className="yc:text-sm yc:text-fg-muted yc:tabular-nums">{duration}</span>
        ) : null}
        <IconButton
          label={t('minimise')}
          icon={<Minimize2 aria-hidden />}
          onClick={() => {
            setMinimised(true);
          }}
        />
      </header>
      {checking ? (
        <PreJoin
          calls={calls}
          call={current}
          media={media}
          snapshot={snapshot}
          lists={lists}
          prefs={prefs}
          onPrefs={setPrefs}
          onChoose={choose}
          viewer={viewer}
        />
      ) : (
        <>
          {large ? null : <CallStage media={media} snapshot={snapshot} dropped={dropped} />}
          {snapshot.audioBlocked ? (
            <p role="alert" className="yc:flex yc:items-center yc:gap-2 yc:text-sm">
              <span>{t('audioBlocked')}</span>
              <Button
                size="sm"
                onClick={() => {
                  void media.startAudio();
                }}
              >
                {t('audioStart')}
              </Button>
            </p>
          ) : null}
          <Problems media={media} snapshot={snapshot} prefs={prefs} />
          {large ? (
            // The meeting's views (m5-web-meeting); while their chunk loads, the controls alone. A
            // chunk that cannot be loaded leaves the small call's tiles and the controls with the
            // boundary's note: the call and its media stay (the window is not unmounted).
            <PartBoundary
              keep={
                <>
                  <CallStage media={media} snapshot={snapshot} />
                  {controls(null)}
                </>
              }
            >
              <Suspense fallback={controls(null)}>
                <Meeting
                  calls={calls}
                  current={current}
                  media={media}
                  snapshot={snapshot}
                  viewer={viewer}
                  Toggle={CallToggle}
                  controls={controls}
                />
              </Suspense>
            </PartBoundary>
          ) : (
            controls(null)
          )}
        </>
      )}
    </section>,
    document.body,
  );
}

function MiniStrip({
  meeting,
  snapshot,
  joined,
  duration,
  onRestore,
}: {
  readonly meeting: boolean;
  readonly snapshot: MediaSnapshot;
  /** Past the check ("Return to call"); before it the strip offers "Join", which opens the check. */
  readonly joined: boolean;
  readonly duration: string | undefined;
  readonly onRestore: () => void;
}) {
  const names = useNames(snapshot.remotes);
  return (
    <CallStrip
      kind={meeting ? 'meeting' : 'call'}
      participants={names}
      count={snapshot.remotes.length + 1}
      {...(duration === undefined ? {} : { duration })}
      joined={joined}
      onAction={onRestore}
      className="yc:rounded-lg yc:border yc:border-line yc:shadow-dialog"
    />
  );
}

/** The first three others' names, in the room's order (the strip draws three faces). */
function useNames(remotes: readonly RemoteView[]): string[] {
  const first = useUserName(remotes.at(0)?.identity);
  const second = useUserName(remotes.at(1)?.identity);
  const third = useUserName(remotes.at(2)?.identity);
  return [first, second, third].slice(0, Math.min(3, remotes.length));
}

/** A `<video>` the library binds to `key`'s track (adaptive stream follows the element). */
function MediaVideo({
  media,
  videoKey,
  self = false,
}: {
  readonly media: CallMediaSession;
  readonly videoKey: string;
  readonly self?: boolean;
}) {
  const element = useRef<HTMLVideoElement>(null);
  useEffect(() => {
    const video = element.current;
    if (video === null) return undefined;
    return media.attachVideo(videoKey, video);
  }, [media, videoKey]);
  return (
    // eslint-disable-next-line jsx-a11y/media-has-caption -- a live call has no caption track
    <video
      ref={element}
      autoPlay
      playsInline
      muted={self}
      data-call-video={videoKey}
      className={self ? 'yc:-scale-x-100' : undefined}
    />
  );
}

function SelfTile({
  media,
  snapshot,
}: {
  readonly media: CallMediaSession;
  readonly snapshot: MediaSnapshot;
}) {
  const selfId = useSelfId();
  const name = useUserName(selfId ?? undefined);
  return (
    <div data-call-tile="self">
      <VideoTile
        name={name}
        self
        videoOn={snapshot.self.cameraOn}
        muted={!snapshot.self.micOn}
        speaking={snapshot.self.speaking && snapshot.self.micOn}
      >
        <MediaVideo media={media} videoKey="self" self />
      </VideoTile>
    </div>
  );
}

function RemoteTile({
  media,
  remote,
}: {
  readonly media: CallMediaSession;
  readonly remote: RemoteView;
}) {
  const name = useUserName(remote.identity);
  return (
    <div data-call-tile={remote.identity}>
      <VideoTile
        name={name}
        videoOn={remote.cameraOn}
        muted={!remote.micOn}
        speaking={remote.speaking}
        quality={remote.quality}
      >
        <MediaVideo media={media} videoKey={remote.identity} />
      </VideoTile>
    </div>
  );
}

/** The small call's tiles: the others, then this device (m5-web-meeting's grid replaces it). */
export function CallStage({
  media,
  snapshot,
  dropped,
}: {
  readonly media: CallMediaSession;
  readonly snapshot: MediaSnapshot;
  /** A 1:1 call's other person, whose connection went and is waited for (P48). */
  readonly dropped?: string | undefined;
}) {
  const t = useT(roomMessages);
  return (
    <div className="yc:grid yc:min-h-0 yc:flex-1 yc:auto-rows-min yc:grid-cols-1 yc:content-center yc:gap-3 yc:overflow-y-auto yc:sm:grid-cols-2">
      {snapshot.remotes.map((remote) => (
        <RemoteTile key={remote.identity} media={media} remote={remote} />
      ))}
      <SelfTile media={media} snapshot={snapshot} />
      {dropped === undefined ? null : (
        <p role="status" data-call-dropped className="yc:text-sm yc:sm:col-span-2">
          {t('otherDropped', { name: dropped })}
        </p>
      )}
      {snapshot.remotes.length === 0 && snapshot.phase === 'connected' && dropped === undefined ? (
        <p className="yc:text-sm yc:text-fg-muted yc:sm:col-span-2">{t('waiting')}</p>
      ) : null}
    </div>
  );
}

const PROBLEM_TEXT = {
  microphone: {
    denied: 'micDenied',
    system: 'micSystem',
    'in-use': 'micInUse',
    none: 'micNone',
    failed: 'micFailed',
  },
  camera: {
    denied: 'cameraDenied',
    system: 'cameraSystem',
    'in-use': 'cameraInUse',
    none: 'cameraNone',
    failed: 'cameraFailed',
  },
} as const;

function problemText(kind: 'microphone' | 'camera', problem: DeviceProblem) {
  return PROBLEM_TEXT[kind][problem];
}

/**
 * "Try again": turns the kind on. One that is on has a problem when the device chosen for it could
 * not be opened (the one before goes on): the chosen device, the remembered one, is tried again.
 */
function tryAgain(
  media: CallMediaSession,
  { self }: MediaSnapshot,
  prefs: DevicePrefs,
  kind: 'microphone' | 'camera',
): void {
  const id = prefs[kind];
  if ((kind === 'microphone' ? self.micOn : self.cameraOn) && id !== undefined)
    void media.chooseDevice(kind, id);
  else void (kind === 'microphone' ? media.setMicrophone(true) : media.setCamera(true));
}

/** The device the lists mark: the one in use (or the one turning the kind on opens). */
function markedDevice(
  { self }: MediaSnapshot,
  lists: DeviceLists,
  prefs: DevicePrefs,
  kind: 'microphone' | 'camera',
): string | undefined {
  return (
    presentDevice(lists[kind], kind === 'microphone' ? self.micDevice : self.cameraDevice) ??
    presentDevice(lists[kind], prefs[kind])
  );
}

const WAITING_TEXT = {
  microphone: ['micWaiting', 'micWaitingShort'],
  camera: ['cameraWaiting', 'cameraWaitingShort'],
  speaker: ['speakerWaiting', 'speakerWaitingShort'],
} as const;

/** What an empty list of a kind says (`short`: in the menu); `undefined`: none was found. */
function useEmptyText({ self }: MediaSnapshot, lists: DeviceLists, short: boolean) {
  const t = useT(roomMessages);
  // A kind whose opening was tried, and the browser answered that there is none.
  const none = { microphone: self.micProblem, camera: self.cameraProblem, speaker: undefined };
  return (kind: DeviceKind): string | undefined =>
    lists.access[kind] === 'granted' || none[kind] === 'none'
      ? undefined
      : t(WAITING_TEXT[kind][short ? 1 : 0]);
}

/** A device that failed, in a sentence, with a retry. */
function Problems({
  media,
  snapshot,
  prefs,
}: {
  readonly media: CallMediaSession;
  readonly snapshot: MediaSnapshot;
  readonly prefs: DevicePrefs;
}) {
  const t = useT(roomMessages);
  const lines: ReactNode[] = [];
  const { micProblem, cameraProblem } = snapshot.self;
  if (micProblem !== undefined)
    lines.push(
      <ProblemLine
        key="microphone"
        text={t(problemText('microphone', micProblem))}
        onRetry={() => {
          tryAgain(media, snapshot, prefs, 'microphone');
        }}
      />,
    );
  if (cameraProblem !== undefined)
    lines.push(
      <ProblemLine
        key="camera"
        text={t(problemText('camera', cameraProblem))}
        onRetry={() => {
          tryAgain(media, snapshot, prefs, 'camera');
        }}
      />,
    );
  return lines.length === 0 ? null : <div className="yc:flex yc:flex-col yc:gap-1">{lines}</div>;
}

function ProblemLine({ text, onRetry }: { readonly text: string; readonly onRetry: () => void }) {
  const t = useT(roomMessages);
  return (
    <p
      role="alert"
      data-call-problem
      className="yc:flex yc:flex-wrap yc:items-center yc:gap-2 yc:text-sm yc:text-danger-fg"
    >
      <span>{text}</span>
      <Button size="sm" variant="secondary" onClick={onRetry}>
        {t('retry')}
      </Button>
    </p>
  );
}

function DeviceMenu({
  snapshot,
  lists,
  prefs,
  onChoose,
  viewer,
}: {
  readonly snapshot: MediaSnapshot;
  readonly lists: DeviceLists;
  readonly prefs: DevicePrefs;
  readonly onChoose: (kind: DeviceKind, id: string) => void;
  /** A webinar's viewer chooses only the speaker (m5-web-meeting). */
  readonly viewer: boolean;
}) {
  const empty = useEmptyText(snapshot, lists, true);
  if (viewer && !speakerChoice()) return null;
  return (
    <Menu align="end" trigger={<CallAction kind="more" />}>
      {viewer ? null : (
        <>
          <DeviceMenuGroup
            kind="microphone"
            devices={lists.microphone}
            value={markedDevice(snapshot, lists, prefs, 'microphone')}
            blocked={lists.access.microphone === 'denied'}
            empty={empty('microphone')}
            onValueChange={(id) => {
              onChoose('microphone', id);
            }}
          />
          <MenuSeparator />
          <DeviceMenuGroup
            kind="camera"
            devices={lists.camera}
            value={markedDevice(snapshot, lists, prefs, 'camera')}
            blocked={lists.access.camera === 'denied'}
            empty={empty('camera')}
            onValueChange={(id) => {
              onChoose('camera', id);
            }}
          />
        </>
      )}
      {speakerChoice() ? (
        <>
          {viewer ? null : <MenuSeparator />}
          <DeviceMenuGroup
            kind="speaker"
            devices={lists.speaker}
            value={presentDevice(lists.speaker, prefs.speaker)}
            empty={empty('speaker')}
            onValueChange={(id) => {
              onChoose('speaker', id);
            }}
          />
        </>
      ) : null}
    </Menu>
  );
}

export function CallControlsRow({
  calls,
  current,
  media,
  snapshot,
  lists,
  prefs,
  onChoose,
  viewer,
  extra,
}: {
  readonly calls: CallsClient;
  readonly current: CurrentCall;
  readonly media: CallMediaSession;
  readonly snapshot: MediaSnapshot;
  readonly lists: DeviceLists;
  readonly prefs: DevicePrefs;
  readonly onChoose: (kind: DeviceKind, id: string) => void;
  /** A webinar's viewer: no microphone or camera control at all (m5-web-meeting). */
  readonly viewer: boolean;
  /** m5-web-meeting's controls (screen sharing, the host's). */
  readonly extra?: ReactNode;
}) {
  const t = useT(roomMessages);
  const [asking, setAsking] = useState(false);
  const id = current.call.id;
  const { self } = snapshot;
  return (
    <footer className="yc:flex yc:flex-wrap yc:items-center yc:justify-center yc:gap-2">
      {viewer ? null : (
        <>
          <CallToggle
            kind="microphone"
            on={self.micOn}
            busy={self.micBusy}
            onToggle={() => void media.setMicrophone(!self.micOn)}
          />
          <CallToggle
            kind="camera"
            on={self.cameraOn}
            busy={self.cameraBusy}
            onToggle={() => void media.setCamera(!self.cameraOn)}
          />
        </>
      )}
      <DeviceMenu
        snapshot={snapshot}
        lists={lists}
        prefs={prefs}
        onChoose={onChoose}
        viewer={viewer}
      />
      {extra}
      <CallAction
        kind="leave"
        onClick={() => {
          void calls.leave(id);
        }}
      />
      {current.call.canEnd ? (
        <Dialog
          open={asking}
          onOpenChange={setAsking}
          title={t('endTitle')}
          description={t('endBody')}
          trigger={<CallAction kind="end" />}
          footer={
            <>
              <Button
                variant="secondary"
                onClick={() => {
                  setAsking(false);
                }}
              >
                {t('endCancel')}
              </Button>
              <Button
                variant="danger"
                onClick={() => {
                  setAsking(false);
                  void calls.end(id);
                }}
              >
                {t('endConfirm')}
              </Button>
            </>
          }
        >
          {null}
        </Dialog>
      ) : null}
    </footer>
  );
}

/** The microphone's level, about a dozen times a second, while the check is shown. */
function useLevel(media: CallMediaSession, on: boolean): number {
  const [level, setLevel] = useState(0);
  useEffect(() => {
    if (!on) return undefined;
    const timer = setInterval(() => {
      setLevel(media.microphoneLevel());
    }, 80);
    return () => {
      clearInterval(timer);
    };
  }, [media, on]);
  return on ? level : 0;
}

function PreJoin({
  calls,
  call,
  media,
  snapshot,
  lists,
  prefs,
  onPrefs,
  onChoose,
  viewer,
}: {
  readonly calls: CallsClient;
  readonly call: CurrentCall;
  readonly media: CallMediaSession;
  readonly snapshot: MediaSnapshot;
  readonly lists: DeviceLists;
  readonly prefs: DevicePrefs;
  readonly onPrefs: (prefs: DevicePrefs) => void;
  readonly onChoose: (kind: DeviceKind, id: string) => void;
  /** A webinar's viewer: nothing to check but the speaker (m5-web-meeting). */
  readonly viewer: boolean;
}) {
  const t = useT(roomMessages);
  const { self } = snapshot;
  const level = useLevel(media, self.micOn);
  const join = useRef<HTMLButtonElement>(null);
  const empty = useEmptyText(snapshot, lists, false);
  // Refused before this call: said as a refusal in it is (in the shell the policy refuses, K6).
  const problemOf = (kind: 'microphone' | 'camera'): DeviceProblem | undefined =>
    (kind === 'microphone' ? self.micProblem : self.cameraProblem) ??
    (lists.access[kind] === 'denied' ? (desktopShell() === null ? 'denied' : 'system') : undefined);
  const micProblem = problemOf('microphone');
  const cameraProblem = problemOf('camera');
  const hint = (kind: 'microphone' | 'camera', problem: DeviceProblem | undefined) =>
    problem === undefined ? undefined : (
      <ProblemLine
        text={t(problemText(kind, problem))}
        onRetry={() => {
          tryAgain(media, snapshot, prefs, kind);
        }}
      />
    );
  const blocked = (problem: DeviceProblem | undefined): boolean =>
    problem === 'denied' || problem === 'system';
  return (
    <div className="yc:flex yc:min-h-0 yc:flex-1 yc:flex-col yc:gap-4 yc:overflow-y-auto yc:md:flex-row">
      {viewer ? (
        <p data-call-viewer="" className="yc:text-sm yc:md:flex-1">
          {t('viewerNote')}
        </p>
      ) : (
        <div className="yc:flex yc:flex-col yc:gap-2 yc:md:flex-1">
          <SelfTile media={media} snapshot={snapshot} />
          <div className="yc:flex yc:items-center yc:justify-center yc:gap-2">
            <CallToggle
              kind="microphone"
              on={self.micOn}
              busy={self.micBusy}
              onToggle={() => void media.setMicrophone(!self.micOn)}
            />
            <CallToggle
              kind="camera"
              on={self.cameraOn}
              busy={self.cameraBusy}
              onToggle={() => {
                const on = !self.cameraOn;
                onPrefs(writeDevicePrefs({ cameraOn: on }));
                void media.setCamera(on);
              }}
            />
          </div>
        </div>
      )}
      <div className="yc:flex yc:flex-col yc:gap-3 yc:md:w-(--yk-layout-panel)">
        {viewer ? null : (
          <>
            <DeviceSelect
              kind="microphone"
              devices={lists.microphone}
              value={
                markedDevice(snapshot, lists, prefs, 'microphone') ?? lists.microphone.at(0)?.id
              }
              onValueChange={(id) => {
                onChoose('microphone', id);
              }}
              blocked={blocked(micProblem)}
              hint={hint('microphone', micProblem)}
              empty={empty('microphone')}
              preview={
                blocked(micProblem) ? undefined : (
                  <>
                    <LevelMeter level={level} />
                    {hint('microphone', micProblem)}
                  </>
                )
              }
            />
            <DeviceSelect
              kind="camera"
              devices={lists.camera}
              value={markedDevice(snapshot, lists, prefs, 'camera') ?? lists.camera.at(0)?.id}
              onValueChange={(id) => {
                onChoose('camera', id);
              }}
              blocked={blocked(cameraProblem)}
              hint={hint('camera', cameraProblem)}
              empty={empty('camera')}
              preview={blocked(cameraProblem) ? undefined : hint('camera', cameraProblem)}
            />
          </>
        )}
        {speakerChoice() ? (
          <DeviceSelect
            kind="speaker"
            devices={lists.speaker}
            value={presentDevice(lists.speaker, prefs.speaker) ?? lists.speaker.at(0)?.id}
            empty={empty('speaker')}
            onValueChange={(id) => {
              onChoose('speaker', id);
            }}
          />
        ) : null}
        <Switch
          label={t('checkShowAgain')}
          checked={prefs.check}
          onCheckedChange={(check) => {
            onPrefs(writeDevicePrefs({ check }));
          }}
        />
        <div className="yc:mt-auto yc:flex yc:flex-wrap yc:justify-end yc:gap-2">
          <Button
            variant="secondary"
            onClick={() => {
              void calls.leave(call.call.id);
            }}
          >
            {t('checkLeave')}
          </Button>
          <Button
            ref={join}
            variant="primary"
            data-call-join
            onClick={() => {
              media.join();
            }}
          >
            {t('checkJoin')}
          </Button>
        </div>
      </div>
    </div>
  );
}
