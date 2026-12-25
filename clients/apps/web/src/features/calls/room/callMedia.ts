// The call's media on this device (docs/m5-plan.md T6, T13, T17, P28, P29; docs/spike-media.md
// §2, §6, §9): the media port the core's calls entry drives (`connect` with each new address and
// token, `disconnect` when the device leaves), the library's events turned into the entry's five
// signals, this device's microphone and camera, the other people's audio, and a plain picture of
// it all for the window. It knows the library only through `library.ts` (a test fakes it).
//
// The token: `connect` hands it to the library's `connect` and drops it. It is never kept here,
// never in the picture, never in a log line or an error's text.
//
// The library's events and the entry's signals (the study's observations, `docs/spike-media.md`):
// - `signalReconnecting` -> `lost`: the signal connection dropped. It is the only early sign of a
//   dead media node (~0.1 s; §6 f), and also what a restart of the `api` node (the proxy) looks
//   like while media keeps flowing (§2). The entry waits two seconds before it asks (T6).
// - `reconnecting` -> `reconnecting`: the library began a full reconnect (ICE failed, ~16 s on a
//   dead node; or a new media process refused to resume the session, §6 f).
// - `reconnected` -> `back`: the library resumed or rejoined by itself. A connection made for a
//   new pair is a fresh connect and reports nothing (the entry owes no `back` after a `connect`).
// - `disconnected` with the server's reason:
//   - CLIENT_INITIATED (1): ours (a leave, a new pair replacing this room): nothing;
//   - DUPLICATE_IDENTITY (2): another device of the person joined (T5; §6 d): `closed`, the
//     entry reads the call (the seat moved: "continues on another device");
//   - every other reason, and none: `gone` (docs/m5-plan.md P40 a). The connection is over and the
//     library will not try again, while the seat may stay: PARTICIPANT_REMOVED (4), ROOM_DELETED
//     (5) and SERVER_SHUTDOWN (3) are the server dropping it (the right to publish taken back, P28;
//     the room made again after a media node restarted, P29; the node going down; or the person
//     removed, or the call ended: the reason alone cannot tell them apart, §6 a and g); a state
//     mismatch, a closed signal, a media failure; and the library giving up after its attempts
//     (`reconnect.ts`; livekit-client 2.26.3 then emits `disconnected` without a reason): with a dead
//     media node behind a living Yanki node after ten tries (~86 s, §6 f, 78 to 93 s in four later
//     pages: each try pays two refused connects of ~2 s), with the Yanki node away 125 to ~136 s
//     after the loss (a failed try costs nothing there; the library's own policy gave up after 34
//     to 52 s). The entry
//     asks where the call is and hands over the next pair whatever its address, or says the call
//     ended, the person was removed or the seat is elsewhere.
// - The join itself: the library never gives up on a wrong address (§2: 43–45 requests in 20 s),
//   so a join that has not connected in `JOIN_TIMEOUT_MS` is abandoned and reported `gone`, as a
//   join the library refused is (a token refused in the two seconds after a demotion, P28).
// - `participantMetadataChanged` of this device's own participant: the server's signal that the
//   person's role changed (P50). It is only counted (`self.recheck`), never read: the page reads the
//   person's list of calls for it, and the role it shows is the read's. Every media session that
//   connects (the window's first, the library's full reconnect, a new pair) is counted once too
//   (P53): a signal sent while no session was there is lost (a new session starts without it).
import type { CallMedia as MediaPair, CallMediaPort, CallMediaSignal } from '@yanki/core/calls';
import type { DeviceKind, DeviceProblem, OpenedKind } from './devices.ts';
import type {
  ExactDevice,
  LibLocalTrack,
  LibParticipant,
  LibRoom,
  LibTrack,
  MediaLibrary,
  MediaSource,
  RoomEventName,
} from './library.ts';

/** A join that has not connected by then is given up (the library would retry forever). */
export const JOIN_TIMEOUT_MS = 15_000;
/**
 * After a publication (and after the library's own full reconnect) the wrapper checks this much
 * later that the server holds each local track, and publishes again what it does not hold (the
 * study saw the camera not come back in two of three restarts, §6 f).
 */
export const PUBLISH_CHECK_MS = 3_000;
const PUBLISH_CHECKS = 3;
/**
 * On a new pair the old room lets go of the local tracks before the new room publishes them: the
 * library's disconnect unpublishes every local track when it finishes, and that takes the shared
 * track's sender away (a camera turned on again or a device switched would then not reach the new
 * room). The library lets go at once unless a publication of the track is still on its way; that
 * is waited for this long at most.
 */
export const TEARDOWN_WAIT_MS = 2_000;

/** The protocol's disconnect reasons the wrapper tells apart (`livekit.DisconnectReason`). */
export const DISCONNECT_REASON = {
  clientInitiated: 1,
  duplicateIdentity: 2,
  serverShutdown: 3,
  participantRemoved: 4,
  roomDeleted: 5,
} as const;

/** The entry's signal for a disconnect with `reason`; `null`: ours, nothing to report. */
export function signalForDisconnect(reason: number | undefined): CallMediaSignal | null {
  if (reason === DISCONNECT_REASON.clientInitiated) return null;
  if (reason === DISCONNECT_REASON.duplicateIdentity) return 'closed';
  return 'gone';
}

/**
 * Where this device's connection is: `idle` before a pair, `connecting`, `connected`,
 * `signal-lost` (the library resumes), `reconnecting` (the library rejoins), `dropped` (gone: the
 * server dropped it, the join failed or timed out, the library gave up; the entry places a new
 * pair), `failed` (another device took the seat; the entry reads the call).
 */
export type MediaPhase =
  'idle' | 'connecting' | 'connected' | 'signal-lost' | 'reconnecting' | 'dropped' | 'failed';

export type ConnectionQualityName = 'good' | 'poor' | 'lost';

/** Another person in the room, as the window draws them. */
export interface RemoteView {
  /** The library's identity: the person's user id (T5). */
  readonly identity: string;
  readonly micOn: boolean;
  readonly cameraOn: boolean;
  /** They share a screen (`m5-web-meeting` draws it: `attachVideo(\`${identity}:screen\`)`). */
  readonly screenOn: boolean;
  readonly speaking: boolean;
  readonly quality: ConnectionQualityName;
}

/** This device. */
export interface SelfView {
  readonly micOn: boolean;
  readonly cameraOn: boolean;
  readonly speaking: boolean;
  /** The server lets this device publish (a webinar's viewer cannot, P28). */
  readonly canPublish: boolean;
  /**
   * P50, P53: how many times the person's calls should be read since the window opened: the
   * server signalled a change of their role (their participant's metadata changed on a live
   * session), or a media session of theirs connected (the first one too: a signal is lost while
   * there is none). Things that arrive together count once. It says nothing about the role itself.
   */
  readonly recheck: number;
  /** Why the microphone or camera is not available, when it failed. */
  readonly micProblem?: DeviceProblem | undefined;
  readonly cameraProblem?: DeviceProblem | undefined;
  /**
   * The device in use while the kind is on (the browser's id for it, also when it is not the one
   * chosen); while it is off, the chosen one, which turning it on opens.
   */
  readonly micDevice?: string | undefined;
  readonly cameraDevice?: string | undefined;
  /** The microphone or camera is being opened. */
  readonly micBusy: boolean;
  readonly cameraBusy: boolean;
  /** This device shares a screen (m5-web-meeting), and what kind of surface. */
  readonly screenOn: boolean;
  readonly screenSurface?: ScreenSurface | undefined;
  /** The browser's picker is open. */
  readonly screenBusy: boolean;
}

/** What a shared screen is (the browser's `displaySurface`). */
export type ScreenSurface = 'monitor' | 'window' | 'browser';

/** How a request to share ended: shared, the person closed the picker, or it failed. */
export type ScreenResult = 'shared' | 'cancelled' | 'failed';

/** Everything the window draws of the media; plain data (no library object, no token). */
export interface MediaSnapshot {
  readonly phase: MediaPhase;
  /** The person joined (past the check): their tracks are published and the others are heard. */
  readonly joined: boolean;
  readonly self: SelfView;
  readonly remotes: readonly RemoteView[];
  /** The browser refuses to play the call's sound until the person presses something. */
  readonly audioBlocked: boolean;
  /** The chosen speaker (`undefined`: the system's default). */
  readonly speaker?: string | undefined;
}

/** Plays the others' audio: an element per track, kept out of the layout. */
export interface AudioHost {
  add(element: HTMLMediaElement): void;
  remove(element: HTMLMediaElement): void;
}

export interface CallMediaOptions {
  readonly library: MediaLibrary;
  /** The entry's `mediaSignal`. */
  readonly signal: (signal: CallMediaSignal) => void;
  /** What a failed device means (`devices.ts` `deviceProblem`, with the permission and shell). */
  readonly classify: (error: unknown, kind: 'microphone' | 'camera') => Promise<DeviceProblem>;
  /**
   * The browser still lists the device (`devices.ts` `listDevices`): a track that ended on a listed
   * device was taken (`in-use`), on a device no longer listed it was unplugged (`none`). Without
   * it an ended track is `in-use`.
   */
  readonly listed?: (kind: 'microphone' | 'camera', deviceId: string) => Promise<boolean>;
  /**
   * A device or the screen could not be opened, once per failed opening. Not told: a permission the
   * person refused, and a share that was not allowed, unless the browser says that the system
   * refused it (a closed picker and a refusal by policy look the same here). Only the error's name may go on (`devices.ts`
   * `openFailure`): its message may hold a device's label.
   */
  readonly openFailed?: (kind: OpenedKind, error: unknown) => void;
  /**
   * An open microphone or camera ended by itself while the browser still lists the device (told
   * as `in-use`). Not told: an unplugged device, and a track stopped here (switched off, another
   * device chosen, the call left), which raises no `ended`.
   */
  readonly trackEnded?: (kind: 'microphone' | 'camera', track: MediaStreamTrack) => void;
  readonly audio: AudioHost;
}

/**
 * The call's media. One per call window (a call is one window; a new pair for the same call is a
 * new room inside it, with the same local tracks).
 */
export interface CallMediaSession {
  /** Attach to the entry (`calls.attachMedia(session.port)`). */
  readonly port: CallMediaPort;
  readonly subscribe: (listener: () => void) => () => void;
  readonly getSnapshot: () => MediaSnapshot;
  /**
   * Opens the microphone (unless `microphoneOn` is false: a reloaded page whose microphone was off,
   * docs/m5-plan.md P52 a) and the camera (when `cameraOn`) on the chosen devices: the check's
   * previews, and what `join` publishes. A failure is told in the picture, never thrown.
   */
  prepare(choice: {
    readonly microphone?: string | undefined;
    readonly camera?: string | undefined;
    readonly cameraOn: boolean;
    readonly microphoneOn?: boolean;
  }): Promise<void>;
  /** Past the check: publish this device's tracks and play the others. */
  join(): void;
  setMicrophone(on: boolean): Promise<void>;
  setCamera(on: boolean): Promise<void>;
  /**
   * Shares a screen (the browser's picker), or stops sharing. Sharing needs the right to publish;
   * it stops by itself when the shared surface goes (the browser's own "stop sharing").
   */
  setScreen(on: boolean): Promise<ScreenResult>;
  /**
   * The videos on screen (m5-web-meeting's grid): `<identity>` (a camera) and
   * `<identity>:screen`. Every other remote video is unsubscribed, and subscribed again when it is
   * shown (T9: no subscription for a video not on screen). `null` (the default, the small call):
   * every video is wanted.
   */
  showVideo(keys: readonly string[] | null): void;
  /**
   * Another device of a kind (a speaker takes effect on the call's sound). It never turns a
   * microphone or camera on: one that is off in the call opens the chosen device when the person
   * turns it on. On the check a kind not opened yet opens its preview (only the person sees it).
   * One that is on moves once the new device has opened; until then, and when it cannot be opened,
   * the one in use goes on (the failure is its problem while the kind stays on).
   */
  chooseDevice(kind: DeviceKind, deviceId: string): Promise<void>;
  /** After `audioBlocked`, from the person's press. */
  startAudio(): Promise<void>;
  /**
   * Shows a video in `element`: `self` (this camera), a person's identity (their camera) or
   * `<identity>:screen`. The library binds the element (adaptive stream follows its size and
   * visibility; no element, no video received). Returns the release.
   */
  attachVideo(key: string, element: HTMLVideoElement): () => void;
  /** The microphone's level now, 0 to 1 (the check's meter). */
  microphoneLevel(): number;
  /** Everything stops: the room, every device (the camera's light goes out), the sound. */
  dispose(): void;
}

const OWN_KINDS = ['microphone', 'camera', 'screen'] as const;

export function createCallMediaSession(options: CallMediaOptions): CallMediaSession {
  const { library, audio } = options;
  const listeners = new Set<() => void>();

  let room: LibRoom | null = null;
  /** Bumped by every connect and by the end: events of an older room are not this call's. */
  let generation = 0;
  let unbind: (() => void) | null = null;
  let joinTimer: ReturnType<typeof setTimeout> | undefined;
  let checkTimer: ReturnType<typeof setTimeout> | undefined;
  let disposed = false;

  let phase: MediaPhase = 'idle';
  let joined = false;
  let audioBlocked = false;
  /** P50, P53: `SelfView.recheck`. */
  let recheck = 0;
  let speaker: string | undefined;
  /** This device's tracks. */
  const own: Record<OpenedKind, LibLocalTrack | null> = {
    microphone: null,
    camera: null,
    screen: null,
  };
  let screenBusy = false;
  /** The remote videos on screen (`showVideo`); `null`: all. */
  let shown: ReadonlySet<string> | null = null;
  const problems: { microphone?: DeviceProblem | undefined; camera?: DeviceProblem | undefined } =
    {};
  /** Being opened now. */
  const busy = { microphone: false, camera: false };
  let analyser: { track: MediaStreamTrack; level(): number; cleanup(): void } | null = null;
  /** The devices the person chose (a device opened again opens the same one). */
  const chosen: { microphone?: string | undefined; camera?: string | undefined } = {};
  /** The old room is letting go of the local tracks (a new pair); publishing waits for it. */
  let teardown: Promise<void> | null = null;

  /** The others' audio elements, by their track. */
  const playing = new Map<LibTrack, HTMLMediaElement>();
  /** The window's video elements by key, and the track bound to each. */
  const videos = new Map<string, { element: HTMLVideoElement; track: LibTrack | null }>();

  let snapshot: MediaSnapshot = build();

  function build(): MediaSnapshot {
    const local = room?.localParticipant;
    const self: SelfView = {
      micOn: own.microphone?.isMuted === false,
      cameraOn: own.camera?.isMuted === false,
      speaking: joined && local?.isSpeaking === true,
      canPublish: publishAllowed(),
      recheck,
      micProblem: problems.microphone,
      cameraProblem: problems.camera,
      micDevice: deviceNow('microphone'),
      cameraDevice: deviceNow('camera'),
      micBusy: busy.microphone,
      cameraBusy: busy.camera,
      screenOn: own.screen !== null,
      screenSurface: surfaceOf(own.screen),
      screenBusy,
    };
    const remotes: RemoteView[] = [];
    if (room !== null && (phase === 'connected' || phase === 'signal-lost'))
      for (const participant of room.remoteParticipants.values())
        remotes.push(remoteView(participant));
    return {
      phase,
      joined,
      self,
      remotes,
      audioBlocked,
      speaker,
    };
  }

  function changed(): void {
    subscribe();
    snapshot = build();
    bindVideos();
    for (const listener of [...listeners]) listener();
  }

  // ---------------------------------------------------------------------------------------------
  // The port
  // ---------------------------------------------------------------------------------------------

  function connect(pair: MediaPair): void {
    if (disposed) return;
    leaveRoom();
    generation += 1;
    const mine = generation;
    const next = library.createRoom(speaker);
    room = next;
    phase = 'connecting';
    unbind = bind(next, mine);
    joinTimer = setTimeout(() => {
      if (mine !== generation || phase !== 'connecting') return;
      // The library keeps trying a wrong address: give it up here.
      leaveRoom();
      phase = 'dropped';
      changed();
      options.signal('gone');
    }, JOIN_TIMEOUT_MS);
    changed();
    // The pair goes to the library here and nowhere else.
    next.connect(pair.url, pair.token).then(
      () => {
        if (mine !== generation) return;
        clearTimeout(joinTimer);
        phase = 'connected';
        recheck += 1;
        audioBlocked = !next.canPlaybackAudio;
        enforcePermission();
        if (joined) {
          publishAll(next, mine);
          playAll(next);
        }
        changed();
      },
      () => {
        // The error's text is the library's and may name the address: it goes nowhere.
        if (mine !== generation) return;
        clearTimeout(joinTimer);
        // livekit-client emits `disconnected` (with the refusal's reason) before it rejects: that
        // event already reported this join, and one refused join is one report.
        const reported = phase === 'dropped' || phase === 'failed';
        leaveRoom();
        if (reported) return;
        phase = 'dropped';
        changed();
        options.signal('gone');
      },
    );
  }

  /** The current room goes (its own events are no longer heard); the local tracks stay. */
  function leaveRoom(): void {
    clearTimeout(joinTimer);
    clearTimeout(checkTimer);
    unbind?.();
    unbind = null;
    stopPlaying();
    for (const entry of videos.values()) unbindVideo(entry);
    const old = room;
    room = null;
    generation += 1;
    if (old === null) return;
    // The old room lets go of the tracks first (`TEARDOWN_WAIT_MS`), then goes.
    // Nothing was published before Join.
    const letGo = (joined ? localTracks() : []).map(([track]) =>
      old.localParticipant.unpublishTrack(track, false).then(
        () => undefined,
        () => undefined,
      ),
    );
    void old.disconnect(false).catch(() => undefined);
    if (letGo.length === 0) return;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const bound = new Promise<void>((resolve) => {
      timer = setTimeout(resolve, TEARDOWN_WAIT_MS);
    });
    const done: Promise<void> = Promise.race([
      Promise.all(letGo).then(() => undefined),
      bound,
    ]).then(() => {
      clearTimeout(timer);
      if (teardown === done) teardown = null;
    });
    teardown = done;
  }

  function release(): void {
    leaveRoom();
    phase = 'idle';
    joined = false;
    for (const kind of OWN_KINDS) drop(kind);
  }

  // ---------------------------------------------------------------------------------------------
  // The library's events
  // ---------------------------------------------------------------------------------------------

  function bind(target: LibRoom, mine: number): () => void {
    const offs: (() => void)[] = [];
    const on = (event: RoomEventName, listener: (...args: never[]) => void): void => {
      target.on(event, listener);
      offs.push(() => target.off(event, listener));
    };
    const current = (): boolean => mine === generation && !disposed;
    const report = (next: MediaPhase, signal: CallMediaSignal): void => {
      if (!current()) return;
      phase = next;
      changed();
      options.signal(signal);
    };
    on('signalReconnecting', () => {
      report('signal-lost', 'lost');
    });
    on('reconnecting', () => {
      report('reconnecting', 'reconnecting');
    });
    on('reconnected', () => {
      if (!current()) return;
      // P50: after a full reconnect the session is new (a resume keeps the old one).
      if (phase === 'reconnecting') recheck += 1;
      report('connected', 'back');
      // The library republishes after a full reconnect; the server is checked anyway (§6 f).
      if (joined) scheduleCheck(target, mine, 0);
    });
    on('disconnected', (reason?: number) => {
      if (!current()) return;
      const signal = signalForDisconnect(reason);
      if (signal === null) return;
      stopPlaying();
      report(signal === 'gone' ? 'dropped' : 'failed', signal);
    });
    on('trackSubscribed', (track: LibTrack) => {
      if (!current()) return;
      if (joined && track.kind === 'audio') play(track);
      changed();
    });
    on('trackUnsubscribed', (track: LibTrack) => {
      if (!current()) return;
      stop(track);
      changed();
    });
    on('audioPlaybackChanged', () => {
      if (!current()) return;
      audioBlocked = !target.canPlaybackAudio;
      changed();
    });
    const refresh = (): void => {
      if (current()) changed();
    };
    for (const event of [
      'participantConnected',
      'participantDisconnected',
      'trackPublished',
      'trackUnpublished',
      'trackMuted',
      'trackUnmuted',
      'localTrackPublished',
      'localTrackUnpublished',
      'activeSpeakersChanged',
      'connectionQualityChanged',
    ] as const)
      on(event, refresh);
    // P28: a right to publish taken back stops this device's capture; one given (a viewer made a
    // co-host, on the live connection) lets the person turn their microphone and camera on.
    on('participantPermissionsChanged', () => {
      if (!current()) return;
      enforcePermission();
      changed();
    });
    // P50: the server changed this person's metadata: their role changed. Counted only; the value
    // is not looked at (P53: every write differs from the one before). A session's first value
    // (`previous` undefined) is no change; while a session is being joined its own count covers it.
    on(
      'participantMetadataChanged',
      (previous: string | undefined, participant?: { readonly identity: string }) => {
        if (!current() || previous === undefined) return;
        if (participant?.identity !== target.localParticipant.identity) return;
        if (phase === 'reconnecting' || phase === 'connecting') return;
        recheck += 1;
        changed();
      },
    );
    return () => {
      for (const off of offs) off();
    };
  }

  // ---------------------------------------------------------------------------------------------
  // Publishing (this device) and playing (the others)
  // ---------------------------------------------------------------------------------------------

  function localTracks(): [LibLocalTrack, MediaSource][] {
    const tracks: [LibLocalTrack, MediaSource][] = [];
    for (const kind of OWN_KINDS) {
      const track = own[kind];
      if (track !== null) tracks.push([track, kind === 'screen' ? 'screen_share' : kind]);
    }
    return tracks;
  }

  function publish(target: LibRoom, track: LibLocalTrack, source: MediaSource): void {
    void target.localParticipant.publishTrack(track, { source }).catch(() => undefined);
  }

  /**
   * The server lets this device publish (P28: a webinar's viewer cannot). Before a connection says,
   * it may: the check's previews open the devices.
   */
  function publishAllowed(target: LibRoom | null = room): boolean {
    return target?.localParticipant.permissions?.canPublish ?? true;
  }

  /** Without the right to publish nothing of this device is captured or published. */
  function enforcePermission(): void {
    if (publishAllowed()) return;
    for (const kind of OWN_KINDS) drop(kind);
  }

  /** A local track goes: out of the room, stopped (the device's light goes out). */
  function drop(kind: OpenedKind): void {
    const track = own[kind];
    if (track === null) return;
    own[kind] = null;
    if (kind === 'microphone') {
      analyser?.cleanup();
      analyser = null;
    }
    if (room !== null)
      void room.localParticipant.unpublishTrack(track, false).catch(() => undefined);
    track.stop();
  }

  function publishAll(target: LibRoom, mine: number): void {
    const go = (): void => {
      if (mine !== generation || disposed || !joined || phase !== 'connected') return;
      if (!publishAllowed(target)) return;
      for (const [track, source] of localTracks()) publish(target, track, source);
      scheduleCheck(target, mine, 0);
    };
    if (teardown === null) go();
    else void teardown.then(go);
  }

  /** The server holds each local track, or it is published again (a few times at most). */
  function scheduleCheck(target: LibRoom, mine: number, attempt: number): void {
    clearTimeout(checkTimer);
    checkTimer = setTimeout(() => {
      if (mine !== generation || disposed || !joined || phase !== 'connected') return;
      if (!publishAllowed(target)) return;
      let missing = false;
      for (const [track, source] of localTracks()) {
        const held = target.localParticipant.getTrackPublication(source);
        if (held?.trackSid !== undefined && held.trackSid !== '' && held.track === track) continue;
        missing = true;
        publish(target, track, source);
      }
      if (missing && attempt + 1 < PUBLISH_CHECKS) scheduleCheck(target, mine, attempt + 1);
    }, PUBLISH_CHECK_MS);
  }

  function play(track: LibTrack): void {
    if (playing.has(track)) return;
    const element = track.attach();
    playing.set(track, element);
    audio.add(element);
  }

  function stop(track: LibTrack): void {
    const element = playing.get(track);
    if (element === undefined) return;
    playing.delete(track);
    track.detach(element);
    audio.remove(element);
  }

  function stopPlaying(): void {
    for (const track of [...playing.keys()]) stop(track);
  }

  function playAll(target: LibRoom): void {
    for (const participant of target.remoteParticipants.values()) {
      const track = participant.getTrackPublication('microphone')?.track;
      if (track !== undefined) play(track);
    }
  }

  // ---------------------------------------------------------------------------------------------
  // Video elements
  // ---------------------------------------------------------------------------------------------

  function trackFor(key: string): LibTrack | null {
    if (key === 'self') return own.camera;
    if (room === null || (phase !== 'connected' && phase !== 'signal-lost')) return null;
    const screen = key.endsWith(':screen');
    const identity = screen ? key.slice(0, -':screen'.length) : key;
    const participant = room.remoteParticipants.get(identity);
    return participant?.getTrackPublication(screen ? 'screen_share' : 'camera')?.track ?? null;
  }

  function unbindVideo(entry: { element: HTMLVideoElement; track: LibTrack | null }): void {
    if (entry.track !== null) entry.track.detach(entry.element);
    entry.track = null;
  }

  function bindVideos(): void {
    for (const [key, entry] of videos) {
      const track = trackFor(key);
      if (track === entry.track) continue;
      unbindVideo(entry);
      if (track !== null) {
        track.attach(entry.element);
        entry.track = track;
      }
    }
  }

  /** Remote videos not on screen are unsubscribed, those on screen subscribed (`showVideo`). */
  function subscribe(): void {
    if (room === null || phase !== 'connected') return;
    for (const participant of room.remoteParticipants.values())
      for (const source of ['camera', 'screen_share'] as const) {
        const publication = participant.getTrackPublication(source);
        const want =
          shown === null ||
          shown.has(source === 'camera' ? participant.identity : `${participant.identity}:screen`);
        if (publication?.setSubscribed !== undefined && publication.isDesired !== want)
          publication.setSubscribed(want);
      }
  }

  const isDisposed = (): boolean => disposed;

  async function setScreen(on: boolean): Promise<ScreenResult> {
    if (!on) {
      drop('screen');
      changed();
      return 'shared';
    }
    if (disposed || own.screen !== null || screenBusy || !publishAllowed()) return 'failed';
    screenBusy = true;
    changed();
    let track: LibLocalTrack;
    try {
      track = await library.createScreen();
    } catch (error) {
      screenBusy = false;
      changed();
      const cancelled = error instanceof Error && error.name === 'NotAllowedError';
      // "Permission denied by system" (as `devices.ts` `deviceProblem` reads it): no closed picker.
      if (!cancelled || /system/i.test(error.message)) options.openFailed?.('screen', error);
      return cancelled ? 'cancelled' : 'failed';
    }
    screenBusy = false;
    // Disposed while the picker was open (the window closed): read anew, not narrowed.
    if (isDisposed() || !publishAllowed()) {
      track.stop();
      changed();
      return 'failed';
    }
    own.screen = track;
    // The browser's own "stop sharing" ends the track: the share is over.
    track.on('ended', () => {
      if (own.screen !== track) return;
      drop('screen');
      changed();
    });
    if (joined && room !== null && phase === 'connected' && teardown === null) {
      publish(room, track, 'screen_share');
      scheduleCheck(room, generation, 0);
    }
    changed();
    return 'shared';
  }

  // ---------------------------------------------------------------------------------------------
  // Devices
  // ---------------------------------------------------------------------------------------------

  function setBusy(kind: 'microphone' | 'camera', value: boolean): void {
    busy[kind] = value;
    changed();
  }

  /** `kind` could not be opened: what it means is kept as its problem, and it is told. */
  async function failed(kind: 'microphone' | 'camera', error: unknown): Promise<void> {
    problems[kind] = await options.classify(error, kind);
    if (problems[kind] !== 'denied') options.openFailed?.(kind, error);
  }

  /** `SelfView.micDevice`, `cameraDevice`. */
  function deviceNow(kind: 'microphone' | 'camera'): string | undefined {
    const track = own[kind];
    return track === null || track.isMuted ? chosen[kind] : captured(track);
  }

  const create = (
    kind: 'microphone' | 'camera',
    deviceId: string | ExactDevice | undefined,
  ): Promise<LibLocalTrack> =>
    kind === 'microphone' ? library.createMicrophone(deviceId) : library.createCamera(deviceId);

  /** `false`: the browser no longer lists the device (unknown counts as listed). */
  const listed = async (kind: 'microphone' | 'camera', id: string | undefined): Promise<boolean> =>
    id === undefined || (await options.listed?.(kind, id)) !== false;

  /** Opens a device; a failure is kept as its problem. */
  async function open(
    kind: 'microphone' | 'camera',
    deviceId: string | undefined,
  ): Promise<LibLocalTrack | null> {
    setBusy(kind, true);
    try {
      const track = await create(kind, deviceId);
      if (disposed) {
        track.stop();
        return null;
      }
      problems[kind] = undefined;
      watch(track, kind);
      return track;
    } catch (error) {
      await failed(kind, error);
      return null;
    } finally {
      setBusy(kind, false);
    }
  }

  /** Opens `kind` on the chosen device and makes it this device's. */
  async function openAndAdopt(kind: 'microphone' | 'camera'): Promise<void> {
    if (!publishAllowed()) return;
    let id: string | undefined;
    let track: LibLocalTrack | null = null;
    // A device chosen while another was opening: that one goes unused, the chosen one is opened.
    do {
      track?.stop();
      id = chosen[kind];
      track = await open(kind, id);
    } while (id !== chosen[kind]);
    if (track !== null) adopt(track, kind);
  }

  /**
   * A device that went away (unplugged, taken by another program or by Windows) is said, and is
   * off: the track is muted, so the toggle shows it off, and turning it on opens the device again
   * (the library's unmute captures an ended track anew). Muting first also keeps the library from
   * moving a published microphone to the default device behind the person's back.
   */
  function watch(track: LibLocalTrack, kind: 'microphone' | 'camera'): void {
    const mine = (): boolean => own[kind] === track;
    const update = (): void => {
      if (mine()) changed();
    };
    track.on('muted', () => {
      if (!mine()) return;
      // Off now, whoever turned it off: a problem it had while on was a failed switch's, and that
      // is over. One that turned it off is said after this.
      problems[kind] = undefined;
      changed();
    });
    track.on('unmuted', update);
    track.on('restarted', () => {
      // It captures again (also after the library's own restart): the problem is over.
      if (!mine()) return;
      problems[kind] = undefined;
      changed();
    });
    track.on('ended', () => {
      if (!mine()) return;
      void (async () => {
        await track.mute().catch(() => undefined);
        const there = await listed(kind, captured(track));
        if (!mine() || disposed) return;
        problems[kind] = there ? 'in-use' : 'none';
        changed();
        if (there) options.trackEnded?.(kind, track.mediaStreamTrack);
      })();
    });
  }

  async function prepare(choice: {
    readonly microphone?: string | undefined;
    readonly camera?: string | undefined;
    readonly cameraOn: boolean;
    readonly microphoneOn?: boolean;
  }): Promise<void> {
    chosen.microphone ??= choice.microphone;
    chosen.camera ??= choice.camera;
    const opening: Promise<void>[] = [];
    // Off: nothing is captured until the person turns it on (`setMicrophone` opens it then).
    if (own.microphone === null && choice.microphoneOn !== false)
      opening.push(openAndAdopt('microphone'));
    if (choice.cameraOn && own.camera === null) opening.push(openAndAdopt('camera'));
    await Promise.all(opening);
  }

  /** A newly opened track becomes this device's (and is published when joined and allowed). */
  function adopt(track: LibLocalTrack, kind: 'microphone' | 'camera'): void {
    if (disposed || !publishAllowed() || own[kind] !== null) {
      track.stop();
      return;
    }
    own[kind] = track;
    if (joined && room !== null && phase === 'connected' && teardown === null) {
      publish(room, track, kind);
      scheduleCheck(room, generation, 0);
    }
    changed();
  }

  /**
   * Moves a track that is on to another device. The library stops the old capture before it asks
   * for the new one, so the new device is opened first, beside it: one that cannot be opened
   * leaves the old one running, which is then the chosen one again. While the new device is held
   * open the library's own opening of it finds it running. A switch that fails even so has nothing
   * captured on a track the library still calls unmuted: it is muted, so the toggle shows it off
   * and turning it on opens the chosen device anew.
   */
  async function switchTo(
    track: LibLocalTrack,
    kind: 'microphone' | 'camera',
    deviceId: string,
  ): Promise<void> {
    // Not when yet another device was chosen meanwhile (that switch says how it went), and not
    // when the track is no longer this device's (the call was left).
    const wanted = (): boolean => chosen[kind] === deviceId && own[kind] === track;
    let opened: LibLocalTrack | undefined;
    try {
      opened = await create(kind, { exact: deviceId });
      if (!wanted()) return;
      await track.setDeviceId({ exact: deviceId });
      // Turned off while the library was opening it: nothing stays open (turning it on opens it).
      if (track.isMuted) track.mediaStreamTrack.stop();
      else if (wanted()) problems[kind] = undefined;
    } catch (error) {
      if (!wanted()) return;
      if (opened !== undefined) await track.mute().catch(() => undefined);
      await failed(kind, error);
      // Turned off meanwhile: the choice stays, for "Try again".
      if (opened === undefined && wanted() && !track.isMuted) chosen[kind] = captured(track);
    } finally {
      opened?.stop();
    }
  }

  /** On or off; on again after a failure opens the device anew. */
  async function setDevice(kind: 'microphone' | 'camera', on: boolean): Promise<void> {
    if (disposed || !publishAllowed()) return;
    const track = own[kind];
    if (track === null) {
      if (on) await openAndAdopt(kind);
      return;
    }
    if (!on) {
      // A muted camera is stopped by the library: its light goes out.
      await track.mute().catch(() => undefined);
      changed();
      return;
    }
    // The call was left (or the right to publish taken back) while the browser was asked for its
    // devices: the library would forget that the track was stopped, and open the device for good.
    const left = (): boolean => own[kind] !== track;
    setBusy(kind, true);
    const id = chosen[kind];
    try {
      // The chosen device, if it is there, unless the track (a microphone runs on while it is off)
      // has it open: it was chosen while the kind was off, or is back after the default stood in.
      if (
        id !== undefined &&
        (track.mediaStreamTrack.readyState === 'ended' || captured(track) !== id) &&
        (await listed(kind, id)) &&
        !left()
      )
        await track.setDeviceId({ exact: id });
      if (left()) return;
      try {
        await track.unmute();
      } catch (error) {
        // The chosen device was unplugged: the system's default stands in for it.
        const there = await listed(kind, id);
        if (left()) return;
        if (there) throw error;
        await track.setDeviceId('default');
        await track.unmute();
      }
      // Another device chosen while this one was opening.
      const now = chosen[kind];
      if (!track.isMuted) problems[kind] = undefined;
      if (now !== undefined && now !== id) await switchTo(track, kind, now);
    } catch (error) {
      await failed(kind, error);
    } finally {
      setBusy(kind, false);
    }
  }

  async function chooseDevice(kind: DeviceKind, deviceId: string): Promise<void> {
    if (disposed) return;
    if (kind === 'speaker') {
      speaker = deviceId;
      if (room !== null) await room.switchActiveDevice('audiooutput', deviceId).catch(() => false);
      changed();
      return;
    }
    chosen[kind] = deviceId;
    const track = own[kind];
    // On the check the choice opens the preview, unless one is opening: that takes it by itself.
    if (track === null && !joined && !busy[kind]) {
      await openAndAdopt(kind);
      return;
    }
    // Off: the choice waits for the person to turn it on. A problem was the device's before it.
    if (track === null || track.isMuted) {
      problems[kind] = undefined;
      changed();
      return;
    }
    // Not busy: the one in use goes on meanwhile, and the person can turn it off.
    await switchTo(track, kind, deviceId);
    changed();
  }

  return {
    port: {
      connect,
      disconnect() {
        release();
        changed();
      },
    },
    subscribe(listener) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    getSnapshot: () => snapshot,
    prepare,
    join() {
      if (disposed || joined) return;
      joined = true;
      if (room !== null && phase === 'connected') {
        publishAll(room, generation);
        playAll(room);
      }
      changed();
    },
    setMicrophone: (on) => setDevice('microphone', on),
    setCamera: (on) => setDevice('camera', on),
    chooseDevice,
    setScreen,
    showVideo(keys) {
      shown = keys === null ? null : new Set(keys);
      changed();
    },
    async startAudio() {
      const target = room;
      if (target === null) return;
      await target.startAudio().catch(() => undefined);
      if (target !== room) return;
      audioBlocked = !target.canPlaybackAudio;
      changed();
    },
    attachVideo(key, element) {
      const entry = { element, track: null as LibTrack | null };
      videos.set(key, entry);
      bindVideos();
      return () => {
        if (videos.get(key) !== entry) return;
        unbindVideo(entry);
        videos.delete(key);
      };
    },
    microphoneLevel() {
      const { microphone } = own;
      if (microphone === null || microphone.isMuted) return 0;
      if (analyser?.track !== microphone.mediaStreamTrack) {
        analyser?.cleanup();
        const made = library.analyse(microphone);
        analyser = made === null ? null : { track: microphone.mediaStreamTrack, ...made };
      }
      return analyser?.level() ?? 0;
    },
    dispose() {
      if (disposed) return;
      release();
      disposed = true;
      changed();
      listeners.clear();
    },
  };
}

/** The device a track captures, as the browser names it. */
const captured = (track: LibLocalTrack): string | undefined =>
  track.mediaStreamTrack.getSettings().deviceId;

function surfaceOf(track: LibLocalTrack | null): ScreenSurface | undefined {
  const surface = track?.mediaStreamTrack.getSettings().displaySurface;
  return surface === 'monitor' || surface === 'window' || surface === 'browser'
    ? surface
    : undefined;
}

function remoteView(participant: LibParticipant): RemoteView {
  const mic = participant.getTrackPublication('microphone');
  const cam = participant.getTrackPublication('camera');
  const screen = participant.getTrackPublication('screen_share');
  const quality = participant.connectionQuality;
  return {
    identity: participant.identity,
    micOn: mic !== undefined && !mic.isMuted,
    cameraOn: cam !== undefined && !cam.isMuted,
    screenOn: screen !== undefined && !screen.isMuted,
    speaking: participant.isSpeaking,
    quality: quality === 'poor' || quality === 'lost' ? quality : 'good',
  };
}
