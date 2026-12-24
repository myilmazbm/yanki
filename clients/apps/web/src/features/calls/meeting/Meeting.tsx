// The meeting views (docs/m5-plan.md T9, T13, T17, P28; m5-web-meeting): a lazy chunk of their own,
// loaded by the call window (`room/CallRoom.tsx`) when the call is a meeting or has more people
// than the small call's layout holds. In place of the small call's tiles they draw:
// - the grid (the kit's `TileGrid`: as many tiles as fit, at most `MAX_TILES`, the rest paged) or
//   the speaker view (one large tile and a strip). A shared screen and a pinned tile take the large
//   place; otherwise the active speaker does, by the rule of `speaker.ts`;
// - only the videos on screen are subscribed (`showVideo`), and each at the size its element has
//   (the library's adaptive stream, `room/media.ts`);
// - screen sharing: one person at a time (the plan does not ask for more); the person sharing sees
//   what they share and stops it with one press; the browser's own "stop sharing" ends it too;
// - the people in the call (who is host, co-host, viewer; whose microphone is off; who shares; who
//   is still connecting) with the host's controls, offered only where the server allows them
//   (docs/protocol.md "Arama uçları"), each answer said in a sentence; this person's own role is the
//   current call's: the person's list of calls is read once when the media server signals that it
//   changed, and once after each media session of theirs connected (P50, P53); a co-host made or
//   unmade is told so;
// - a webinar: a viewer has no microphone, camera or share control at all (the window draws none,
//   `CallRoom.tsx`); promoted on the live connection, the controls appear and nothing opens until
//   the person turns it on; demoted, the window says so and comes back as a viewer by itself.
import type {
  CallParticipant,
  CallProblem,
  CallRole,
  CallsClient,
  CurrentCall,
} from '@yanki/core/calls';
import type { Translate } from '@yanki/i18n';
import {
  Ellipsis,
  LayoutGrid,
  Link2,
  MicOff,
  Pin,
  PinOff,
  ScreenShare,
  SquareUser,
  Users,
  X,
} from 'lucide-react';
import { useCallback, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { useSelfId, useUserName } from '../../../data/index.ts';
import { desktopShell } from '../../../platform/desktopCall.ts';
import {
  Button,
  Dialog,
  IconButton,
  Menu,
  MenuItem,
  MenuSeparator,
  useT,
} from '../../../ui/index.ts';
import type { CallToggle } from '../../../ui/call/CallControls.tsx';
import { TileGrid } from '../../../ui/call/TileGrid.tsx';
import type { TilePlace } from '../../../ui/call/TileGrid.tsx';
import { VideoTile } from '../../../ui/call/VideoTile.tsx';
import type { CallMediaSession, MediaSnapshot, RemoteView } from '../room/callMedia.ts';
import './meeting.css';
import type tr from './i18n.tr.ts';
import { meetingMessages } from './messages.ts';
import { firstShare, followSpeaker, NO_SPEAKER } from './speaker.ts';
import type { SpeakerState } from './speaker.ts';

/** Most videos on screen at once (T9: 16 to start with, never fewer than 9). */
export const MAX_TILES = 16;
/** The people list is read again this long after the room's set of people stopped changing. */
export const PEOPLE_SETTLE_MS = 1_000;
/** While the people list is open it is read again this often (a role changed by another host). */
export const PEOPLE_REFRESH_MS = 20_000;
/** A notice of the meeting (a control's answer, a promotion) stays this long. */
const NOTICE_MS = 10_000;
/** The speaker view looks again at who speaks this often (speaking flags do not tick). */
const SPEAKER_TICK_MS = 500;

export interface MeetingRoomProps {
  readonly calls: CallsClient;
  readonly current: CurrentCall;
  readonly media: CallMediaSession;
  readonly snapshot: MediaSnapshot;
  /** A webinar's viewer (the window decides: the server's right on the live connection). */
  readonly viewer: boolean;
  /** The window's control row with the meeting's own controls in it. */
  readonly controls: (extra: ReactNode) => ReactNode;
  /**
   * The kit's toggle, handed over by the window: imported here it would split the calls' idle
   * chunk (the bundler moves a module shared two lazy levels apart into a chunk of its own).
   */
  readonly Toggle: typeof CallToggle;
}

/** The meeting catalog's translate function. */
export type MeetingTranslate = Translate<typeof tr>;

/** The key of a person's shared screen in the grid. */
const screenKey = (identity: string): string => `${identity}:screen`;

/** Whether this platform can share a screen (inside the desktop shell, only when it says so). */
export function canShareScreen(): boolean {
  const shell = desktopShell();
  if (shell !== null && !shell.screenShare) return false;
  return (
    typeof (navigator.mediaDevices as MediaDevices | undefined)?.getDisplayMedia === 'function'
  );
}

/** What the host's controls may do to `target`, by the protocol's rules ("Arama uçları"). */
export function hostControls(options: {
  readonly kind: string;
  readonly me: CallRole | undefined;
  readonly self: string | null;
  readonly host: string;
  readonly target: string;
  readonly role: CallRole | undefined;
  readonly micOn: boolean;
}): { readonly mute: boolean; readonly remove: boolean; readonly cohost: boolean } {
  const { kind, me, self, host, target, role, micOn } = options;
  const hosting = kind === 'meeting' && (me === 'host' || me === 'cohost') && target !== self;
  return {
    mute: hosting && micOn,
    remove: hosting && target !== host && role !== 'host',
    cohost: hosting && me === 'host' && role !== undefined && role !== 'host',
  };
}

/** The sentence for a host control's refusal (`name`: the person it was about). */
export function hostProblem(
  t: MeetingTranslate,
  problem: CallProblem,
  name: string,
): string | null {
  switch (problem) {
    case 'media-unavailable':
      // A mute the media node did not carry out (503): said, never taken for a fault of the call.
      return t('hostMediaDown', { name });
    case 'forbidden':
      return t('hostForbidden');
    case 'not-found':
      return t('hostGone', { name });
    case 'rate-limited':
      return t('hostBusy');
    case 'ended':
    case 'removed':
    case 'unavailable':
      // The window says the call is over (or this device is out of it).
      return null;
    case 'answered-elsewhere':
    case 'full':
    case 'ring-not-allowed':
    case 'network':
    case 'failed':
      return t('hostFailed');
  }
}

/**
 * The people of the call as `read` gives them (seated ones), read when shown, and again once the
 * room's people stop changing or `refresh` grew; `null` until the first answer. A host's control of
 * this page (`controlled` counts them) is a read of its own, at once: one that waits for the room
 * to settle still runs, as the server may not have recorded a departure yet when the control's does.
 */
function usePeople(
  calls: CallsClient,
  callId: string,
  enabled: boolean,
  roomKey: string,
  refresh: number,
  controlled: number,
): CallParticipant[] | null {
  const [people, setPeople] = useState<CallParticipant[] | null>(null);
  const first = useRef(true);
  /** The controls already seen: only a new one starts a read. */
  const seen = useRef(controlled);
  /** The reads started, and the newest one shown: an older read's late answer is not taken. */
  const started = useRef(0);
  const shown = useRef(0);

  /** Starts a read; the returned function lets its answer go. */
  const read = useCallback((): (() => void) => {
    let live = true;
    const mine = ++started.current;
    void calls.read(callId).then((result) => {
      if (!live || mine < shown.current || !result.ok || result.participants === undefined) return;
      shown.current = mine;
      setPeople(result.participants.filter((p) => p.state === 'joined'));
    });
    return () => {
      live = false;
    };
  }, [calls, callId]);

  useEffect(() => {
    if (!enabled) return undefined;
    let letGo: (() => void) | undefined;
    const timer = setTimeout(
      () => {
        first.current = false;
        letGo = read();
      },
      first.current ? 0 : PEOPLE_SETTLE_MS,
    );
    return () => {
      clearTimeout(timer);
      letGo?.();
    };
  }, [read, enabled, roomKey, refresh]);

  useEffect(() => {
    const isNew = seen.current !== controlled;
    seen.current = controlled;
    return enabled && isNew ? read() : undefined;
  }, [read, enabled, controlled]);
  return people;
}

export function MeetingRoom({
  calls,
  current,
  media,
  snapshot,
  viewer,
  controls,
  Toggle,
}: MeetingRoomProps) {
  const t = useT(meetingMessages);
  const call = current.call;
  const selfId = useSelfId();
  const { self, remotes } = snapshot;
  const meeting = call.kind === 'meeting';
  const hosting = meeting && (call.role === 'host' || call.role === 'cohost');

  const [layout, setLayout] = useState<'grid' | 'speaker'>('grid');
  const [pinned, setPinned] = useState<string | null>(null);
  const [panel, setPanel] = useState(false);
  const [notice, say] = useState<string | null>(null);
  const [refresh, setRefresh] = useState(0);
  const [controlled, setControlled] = useState(0);
  const [removing, setRemoving] = useState<{ readonly id: string; readonly name: string } | null>(
    null,
  );
  useEffect(() => {
    if (notice === null) return undefined;
    const timer = setTimeout(() => {
      say(null);
    }, NOTICE_MS);
    return () => {
      clearTimeout(timer);
    };
  }, [notice]);

  // The people list (with the roles): read while the list is open and for the hosts' controls,
  // not by every viewer of a large webinar at every arrival.
  const roomKey = remotes
    .map((r) => r.identity)
    .sort((a, b) => (a < b ? -1 : a > b ? 1 : 0))
    .join(' ');
  useEffect(() => {
    if (!panel) return undefined;
    const timer = setInterval(() => {
      setRefresh((n) => n + 1);
    }, PEOPLE_REFRESH_MS);
    return () => {
      clearInterval(timer);
    };
  }, [panel]);
  const people = usePeople(
    calls,
    call.id,
    meeting && (panel || hosting),
    roomKey,
    refresh,
    controlled,
  );
  const roles = new Map(people?.map((p) => [p.userId, p.role]));

  // The person's own role is the current call's, and the person's list of calls is read once
  // (through the entry, so the current call's view carries the seat's role; the list has no
  // participants, so the read is the same size whatever the meeting's, P53) when the media says it
  // may have changed: the server's signal of a role change or a media session that connected
  // (`self.recheck`, P50), or a webinar's right to speak given on the live connection or taken back
  // (the server drops the connection; the entry places a viewer's pair, P28). What arrives together
  // is one read. A hint starts no read; the signal's value is never looked at.
  const live = snapshot.phase === 'connected' || snapshot.phase === 'signal-lost';
  const canPublish = live && self.canPublish;
  const previousPublish = useRef(canPublish);
  // From 0, not from the first value seen: a session that connected before this view mounted is
  // still read for once.
  const previousRecheck = useRef(0);
  useEffect(() => {
    const signalled = self.recheck !== previousRecheck.current;
    previousRecheck.current = self.recheck;
    const publish = call.webinar && live && canPublish !== previousPublish.current;
    if (live) previousPublish.current = canPublish;
    if (meeting && (signalled || publish)) void calls.refresh();
  }, [calls, call.webinar, meeting, live, canPublish, self.recheck]);
  // Each change of the person's own role is said in one sentence.
  const previousRole = useRef(call.role);
  useEffect(() => {
    const before = previousRole.current;
    previousRole.current = call.role;
    if (before === undefined || before === call.role) return;
    const key = call.webinar
      ? call.role === 'viewer' && (before === 'cohost' || before === 'host')
        ? 'demoted'
        : before === 'viewer' && call.role === 'cohost'
          ? 'promoted'
          : null
      : call.role === 'cohost'
        ? 'madeCohost'
        : before === 'cohost'
          ? 'unmadeCohost'
          : null;
    if (key !== null) say(t(key));
  }, [call.role, call.webinar, t]);

  // Screen sharing: one at a time. Two who started at once: the lowest identity keeps it.
  const sharers = remotes.filter((r) => r.screenOn).map((r) => r.identity);
  const mine = self.screenOn && selfId !== null;
  const shown = firstShare(mine ? [...sharers, selfId] : sharers);
  const otherSharer = sharers.find((id) => id !== selfId);
  const otherName = useUserName(otherSharer);
  useEffect(() => {
    if (mine && shown !== undefined && shown !== selfId) {
      void media.setScreen(false).then(() => {
        say(t('shareTakenOver', { name: otherName }));
      });
    }
  }, [mine, shown, selfId, media, otherName, t]);
  const wasSharing = useRef(self.screenOn);
  useEffect(() => {
    if (wasSharing.current && !self.screenOn) say(t('shareEnded'));
    wasSharing.current = self.screenOn;
  }, [self.screenOn, t]);

  // The tiles: a shared screen first, this device, the others. In a webinar only the host, the
  // co-hosts known from the list and anyone with something on get a tile: the viewers are in the
  // people list.
  const shareTile = shown !== undefined && shown !== selfId ? screenKey(shown) : undefined;
  const speakers = call.webinar
    ? remotes.filter(
        (r) =>
          r.micOn ||
          r.cameraOn ||
          r.screenOn ||
          r.identity === call.startedBy ||
          roles.get(r.identity) === 'cohost',
      )
    : remotes;
  const keys = [
    ...(shareTile === undefined ? [] : [shareTile]),
    ...(viewer ? [] : ['self']),
    ...speakers.map((r) => r.identity),
  ];

  // The speaker view's large tile.
  const [speaking, setSpeaking] = useState<SpeakerState>(NO_SPEAKER);
  const large = pinned !== null && keys.includes(pinned) ? pinned : shareTile;
  const view = large !== undefined ? 'speaker' : layout;
  const present = speakers.map((r) => r.identity);
  const talking = speakers.filter((r) => r.speaking).map((r) => r.identity);
  const room = useRef({ present, talking });
  useEffect(() => {
    room.current = { present, talking };
  });
  // In the speaker view the rule looks at who speaks every `SPEAKER_TICK_MS`.
  const following = view === 'speaker' && large === undefined;
  useEffect(() => {
    if (!following) return undefined;
    const timer = setInterval(() => {
      setSpeaking((state) =>
        followSpeaker(
          state,
          room.current.present,
          new Set(room.current.talking),
          performance.now(),
        ),
      );
    }, SPEAKER_TICK_MS);
    return () => {
      clearInterval(timer);
    };
  }, [following]);
  // This device's own person is never the large tile while someone else is there (`speaker.ts`):
  // before the rule's first look, and when the one it chose has left, the first other person is.
  const followed = speaking.main !== undefined && present.includes(speaking.main);
  const main =
    large ??
    (followed ? speaking.main : undefined) ??
    present.at(0) ??
    keys.find((key) => key !== 'self') ??
    keys.at(0);

  // Only what is on screen is subscribed; nothing once the views go (minimised, or left).
  const onVisible = useCallback(
    (visible: readonly string[]) => {
      media.showVideo(visible.filter((key) => key !== 'self'));
    },
    [media],
  );
  useEffect(
    () => () => {
      media.showVideo([]);
    },
    [media],
  );

  const host = async (
    run: () => Promise<{ ok: true } | { ok: false; problem: CallProblem }>,
    done: string,
    name: string,
  ): Promise<void> => {
    const result = await run();
    const text = result.ok ? done : hostProblem(t, result.problem, name);
    if (text !== null) say(text);
    setControlled((n) => n + 1);
  };

  const remoteOf = (id: string): RemoteView | undefined => remotes.find((r) => r.identity === id);
  const menuFor = (id: string, name: string, pinKey: string | null): ReactNode => {
    const allowed = hostControls({
      kind: call.kind,
      me: call.role,
      self: selfId,
      host: call.startedBy,
      target: id,
      role: roles.get(id),
      micOn: remoteOf(id)?.micOn === true,
    });
    const pin = pinKey !== null;
    if (!pin && !allowed.mute && !allowed.remove && !allowed.cohost) return null;
    const isPinned = pin && pinned === pinKey;
    return (
      <Menu
        align="end"
        trigger={
          <IconButton
            size="sm"
            label={t('tileActions', { name })}
            icon={<Ellipsis aria-hidden />}
          />
        }
      >
        {pin ? (
          <MenuItem
            icon={isPinned ? <PinOff aria-hidden /> : <Pin aria-hidden />}
            onSelect={() => {
              setPinned(isPinned ? null : pinKey);
            }}
          >
            {t(isPinned ? 'unpin' : 'pin')}
          </MenuItem>
        ) : null}
        {pin && (allowed.mute || allowed.remove || allowed.cohost) ? <MenuSeparator /> : null}
        {allowed.mute ? (
          <MenuItem
            icon={<MicOff aria-hidden />}
            onSelect={() => {
              void host(() => calls.mute(call.id, id), t('mutedDone', { name }), name);
            }}
          >
            {t('mute')}
          </MenuItem>
        ) : null}
        {allowed.cohost ? (
          <MenuItem
            onSelect={() => {
              const make = roles.get(id) !== 'cohost';
              void host(
                () => calls.setCohost(call.id, id, make),
                t(make ? 'cohostDone' : 'cohostUndone', { name }),
                name,
              );
            }}
          >
            {t(
              roles.get(id) !== 'cohost'
                ? 'makeCohost'
                : call.webinar
                  ? 'unmakeCohostWebinar'
                  : 'unmakeCohost',
            )}
          </MenuItem>
        ) : null}
        {allowed.remove ? (
          <MenuItem
            danger
            onSelect={() => {
              setRemoving({ id, name });
            }}
          >
            {t('remove')}
          </MenuItem>
        ) : null}
      </Menu>
    );
  };

  const renderTile = (key: string, place: TilePlace): ReactNode => (
    <MeetingTile
      key={key}
      tileKey={key}
      media={media}
      snapshot={snapshot}
      remote={remoteOf(key.endsWith(':screen') ? key.slice(0, -':screen'.length) : key)}
      fill={place === 'main'}
      pinned={pinned === key}
      menuFor={menuFor}
    />
  );

  const shareable = !viewer && canShareScreen();
  const surface = self.screenSurface;
  const extra = (
    <>
      {shareable ? (
        <Toggle
          kind="screen"
          on={self.screenOn}
          busy={self.screenBusy}
          {...(otherSharer !== undefined && !self.screenOn
            ? { disabledReason: t('shareBusyOther', { name: otherName }) }
            : {})}
          onToggle={() => {
            void media.setScreen(!self.screenOn).then((result) => {
              if (result === 'failed') say(t('shareFailed'));
            });
          }}
        />
      ) : null}
      <IconButton
        label={t(view === 'grid' ? 'layoutSpeaker' : 'layoutGrid')}
        icon={view === 'grid' ? <SquareUser aria-hidden /> : <LayoutGrid aria-hidden />}
        onClick={() => {
          setPinned(null);
          setLayout(view === 'grid' ? 'speaker' : 'grid');
        }}
      />
      {meeting ? (
        <IconButton
          label={t('peopleCount', { count: remotes.length + 1 })}
          icon={<Users aria-hidden />}
          aria-pressed={panel}
          onClick={() => {
            setPanel(!panel);
          }}
        />
      ) : null}
      {call.secret === undefined ? null : (
        <CopyLink callId={call.id} secret={call.secret} say={say} t={t} />
      )}
    </>
  );

  return (
    <div data-meeting="" className="yc:flex yc:min-h-0 yc:flex-1 yc:flex-col yc:gap-2">
      {self.screenOn ? (
        <p
          data-meeting-sharing=""
          className="yc:flex yc:flex-wrap yc:items-center yc:justify-center yc:gap-2 yc:text-sm"
        >
          <ScreenShare aria-hidden className="yc:size-(--yk-size-icon-sm)" />
          <span>
            {t(
              surface === 'monitor'
                ? 'sharingMonitor'
                : surface === 'window'
                  ? 'sharingWindow'
                  : surface === 'browser'
                    ? 'sharingBrowser'
                    : 'sharingOther',
            )}
          </span>
          <Button
            size="sm"
            variant="danger"
            data-meeting-stop-share=""
            onClick={() => {
              void media.setScreen(false);
            }}
          >
            {t('shareStop')}
          </Button>
        </p>
      ) : null}
      <p role="status" data-meeting-notice="" className="yc:text-center yc:text-sm">
        {notice}
      </p>
      <div className="yc:flex yc:min-h-0 yc:flex-1 yc:gap-2">
        <TileGrid
          keys={keys}
          maxTiles={MAX_TILES}
          layout={view}
          {...(main === undefined ? {} : { speaker: main })}
          renderTile={renderTile}
          onVisibleChange={onVisible}
          className="yc:min-w-0 yc:flex-1"
        />
        {panel ? (
          <PeoplePanel
            people={people}
            snapshot={snapshot}
            selfId={selfId}
            menuFor={menuFor}
            onClose={() => {
              setPanel(false);
            }}
          />
        ) : null}
      </div>
      {controls(extra)}
      <Dialog
        open={removing !== null}
        onOpenChange={(open) => {
          if (!open) setRemoving(null);
        }}
        title={t('removeTitle', { name: removing?.name ?? '' })}
        description={t('removeBody')}
        footer={
          <>
            <Button
              variant="secondary"
              onClick={() => {
                setRemoving(null);
              }}
            >
              {t('removeCancel')}
            </Button>
            <Button
              variant="danger"
              data-meeting-remove-confirm=""
              onClick={() => {
                const target = removing;
                setRemoving(null);
                if (target !== null)
                  void host(
                    () => calls.remove(call.id, target.id),
                    t('removedDone', { name: target.name }),
                    target.name,
                  );
              }}
            >
              {t('removeConfirm')}
            </Button>
          </>
        }
      >
        {null}
      </Dialog>
    </div>
  );
}

/** A `<video>` the library binds to `videoKey`'s track (adaptive stream follows the element). */
function MediaVideo({
  media,
  videoKey,
}: {
  readonly media: CallMediaSession;
  readonly videoKey: string;
}) {
  const element = useRef<HTMLVideoElement>(null);
  useEffect(() => {
    const video = element.current;
    if (video === null) return undefined;
    return media.attachVideo(videoKey, video);
  }, [media, videoKey]);
  const self = videoKey === 'self';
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

function MeetingTile({
  tileKey,
  media,
  snapshot,
  remote,
  fill,
  pinned,
  menuFor,
}: {
  readonly tileKey: string;
  readonly media: CallMediaSession;
  readonly snapshot: MediaSnapshot;
  readonly remote: RemoteView | undefined;
  readonly fill: boolean;
  readonly pinned: boolean;
  readonly menuFor: (id: string, name: string, pinKey: string | null) => ReactNode;
}) {
  const selfId = useSelfId();
  const self = tileKey === 'self';
  const screen = tileKey.endsWith(':screen');
  const name = useUserName(self ? (selfId ?? undefined) : remote?.identity);
  const menu = self || remote === undefined ? null : menuFor(remote.identity, name, tileKey);
  return (
    <div data-call-tile={tileKey} className={fill ? 'yc:size-full' : undefined}>
      <VideoTile
        name={name}
        self={self}
        variant={screen ? 'screen' : 'camera'}
        videoOn={
          self
            ? snapshot.self.cameraOn
            : screen
              ? remote?.screenOn === true
              : remote?.cameraOn === true
        }
        muted={screen ? false : self ? !snapshot.self.micOn : remote?.micOn !== true}
        speaking={
          !screen &&
          (self ? snapshot.self.speaking && snapshot.self.micOn : remote?.speaking === true)
        }
        pinned={pinned}
        {...(remote === undefined || screen ? {} : { quality: remote.quality })}
        {...(menu === null ? {} : { menu })}
        fill={fill}
      >
        <MediaVideo media={media} videoKey={tileKey} />
      </VideoTile>
    </div>
  );
}

function PeoplePanel({
  people,
  snapshot,
  selfId,
  menuFor,
  onClose,
}: {
  readonly people: CallParticipant[] | null;
  readonly snapshot: MediaSnapshot;
  readonly selfId: string | null;
  readonly menuFor: (id: string, name: string, pinKey: string | null) => ReactNode;
  readonly onClose: () => void;
}) {
  const t = useT(meetingMessages);
  // The seated people as the server lists them, and anyone already in the room it did not list yet.
  const ids = people?.map((p) => p.userId) ?? [];
  const inRoom = new Set(snapshot.remotes.map((r) => r.identity));
  for (const id of inRoom) if (!ids.includes(id)) ids.push(id);
  if (selfId !== null && !ids.includes(selfId)) ids.unshift(selfId);
  const roles = new Map(people?.map((p) => [p.userId, p.role]));
  return (
    <aside
      aria-label={t('people')}
      data-meeting-people=""
      className="yc:flex yc:w-64 yc:shrink-0 yc:flex-col yc:gap-2 yc:overflow-y-auto yc:rounded-lg yc:border yc:border-line yc:p-2"
    >
      <div className="yc:flex yc:items-center yc:justify-between">
        <h3 className="yc:font-semibold">{t('peopleCount', { count: ids.length })}</h3>
        <IconButton size="sm" label={t('closePeople')} icon={<X aria-hidden />} onClick={onClose} />
      </div>
      <ul className="yc:flex yc:flex-col yc:gap-1">
        {ids.map((id) => (
          <PersonRow
            key={id}
            id={id}
            self={id === selfId}
            role={roles.get(id)}
            remote={snapshot.remotes.find((r) => r.identity === id)}
            snapshot={snapshot}
            connecting={id !== selfId && !inRoom.has(id)}
            menuFor={menuFor}
          />
        ))}
      </ul>
    </aside>
  );
}

const ROLE_TEXT = {
  host: 'roleHost',
  cohost: 'roleCohost',
  viewer: 'roleViewer',
  participant: undefined,
} as const;

function PersonRow({
  id,
  self,
  role,
  remote,
  snapshot,
  connecting,
  menuFor,
}: {
  readonly id: string;
  readonly self: boolean;
  readonly role: CallRole | undefined;
  readonly remote: RemoteView | undefined;
  readonly snapshot: MediaSnapshot;
  readonly connecting: boolean;
  readonly menuFor: (id: string, name: string, pinKey: string | null) => ReactNode;
}) {
  const t = useT(meetingMessages);
  const name = useUserName(id);
  const roleText = role === undefined ? undefined : ROLE_TEXT[role];
  const micOff = self ? !snapshot.self.micOn : remote !== undefined && !remote.micOn;
  const sharing = self ? snapshot.self.screenOn : remote?.screenOn === true;
  const marks = [
    roleText === undefined ? null : t(roleText),
    micOff ? t('micOffMark') : null,
    sharing ? t('sharingMark') : null,
    connecting ? t('connectingMark') : null,
  ].filter((mark) => mark !== null);
  return (
    <li data-meeting-person={id} className="yc:flex yc:items-center yc:gap-2 yc:text-sm">
      <span className="yc:min-w-0 yc:flex-1">
        <span className="yc:block yc:truncate">{self ? t('you', { name }) : name}</span>
        {marks.length === 0 ? null : (
          <span className="yc:block yc:truncate yc:text-fg-muted">{marks.join(' · ')}</span>
        )}
      </span>
      {micOff ? <MicOff aria-hidden className="yc:size-(--yk-size-icon-sm)" /> : null}
      {self ? null : menuFor(id, name, null)}
    </li>
  );
}

function CopyLink({
  callId,
  secret,
  say,
  t,
}: {
  readonly callId: string;
  readonly secret: string;
  readonly say: (text: string) => void;
  readonly t: MeetingTranslate;
}) {
  return (
    <IconButton
      label={t('copyLink')}
      icon={<Link2 aria-hidden />}
      onClick={() => {
        // The secret stays in the fragment: no request line carries it (docs/protocol.md).
        const link = `${window.location.origin}/meet/${callId}#${secret}`;
        void Promise.resolve()
          .then(() => navigator.clipboard.writeText(link))
          .then(
            () => {
              say(t('linkCopied'));
            },
            () => {
              say(t('linkCopyFailed'));
            },
          );
      }}
    />
  );
}
