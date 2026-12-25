// The media chunk (docs/m5-plan.md T13, T17; docs/spike-media.md §4, §5): the one module of the
// application that imports the media library, `livekit-client` (Apache-2.0; pinned at the
// version the study measured). It is imported by the call window when a call opens, never by the
// first load or the idle calls chunk; its size has its own budget (`scripts/measure-size.mjs`,
// "calls: media library"). The library's ready-made component package is not used, and neither
// is end-to-end encryption (its worker is a separate file and never enters the build).
//
// The quality options of T17 are set here, explicitly and in one place; each names the study's
// section that saw it work on this product's setup.
import {
  createAudioAnalyser,
  createLocalAudioTrack,
  createLocalScreenTracks,
  createLocalVideoTrack,
  LogLevel,
  Room,
  RoomEvent,
  ScreenSharePresets,
  setLogLevel,
  Track,
  VideoPresets,
} from 'livekit-client';
import type {
  LocalAudioTrack,
  LocalTrack,
  RoomOptions,
  TrackPublishOptions,
  VideoCaptureOptions,
} from 'livekit-client';
import { createCallMediaSession } from './callMedia.ts';
import type { CallMediaOptions, CallMediaSession } from './callMedia.ts';
import type {
  LibLocalParticipant,
  LibRoom,
  MediaLibrary,
  MediaSource,
  RoomEventName,
} from './library.ts';
import { keepTrying } from './reconnect.ts';

// The library logs to the console at `info` by default (its own lines name no token: the signal
// address is redacted, docs/spike-media.md §7); warnings and errors are enough here.
setLogLevel(LogLevel.warn);

/** The camera is captured at 720p: the top of the three layers below. */
export const CAMERA_CAPTURE: VideoCaptureOptions = { resolution: VideoPresets.h720.resolution };

/** T17's room options. */
export const ROOM_OPTIONS: RoomOptions = {
  // §5: the subscriber takes the layer its element needs and nothing for a hidden or off-screen
  // element (0 kbps within 1-2 s); with `pauseVideoInBackground` (the library's default) video
  // also pauses while the page is hidden (a minimised window or the tray): sound goes on.
  adaptiveStream: true,
  // §5: the publisher stops the layers nobody takes (within ~1 s; the last after LiveKit's 5 s).
  dynacast: true,
  // Speech capture: the browser's echo cancellation, noise suppression and gain control.
  audioCaptureDefaults: { echoCancellation: true, noiseSuppression: true, autoGainControl: true },
  videoCaptureDefaults: CAMERA_CAPTURE,
  publishDefaults: {
    // §5: VP8 with three simultaneous layers was accepted: q 320x180, h 640x360, f 1280x720.
    videoCodec: 'vp8',
    simulcast: true,
    videoSimulcastLayers: [VideoPresets.h180, VideoPresets.h360],
    // §5: Opus DTX was accepted (`usedtx=1` on the sender's codec line).
    dtx: true,
    // §5: RED. With the real media server (flow D4, docs/m5-measurements.md) it is negotiated and
    // sent: the answer puts red first and the audio carries about twice the payload per packet of
    // a run with it off. The sender's statistics name Opus's payload type either way.
    red: true,
    // §5: a shared screen at 1080p, 15 frames a second (m5-web-meeting publishes it).
    screenShareEncoding: ScreenSharePresets.h1080fps15.encoding,
  },
  // Our tracks move with the call: a new pair is a new room, and the same tracks are published
  // there; they stop when the call ends (`callMedia.ts`).
  stopLocalTrackOnUnpublish: false,
  // A page that goes tells the media server at once (the library's default), so the others see it
  // go. It is not a leave: the server keeps the seat for 45 s for the same seat's new session
  // (docs/m5-plan.md P48, P52 b). A reloaded tab takes its seat back (`../root.tsx`); a closed
  // tab's seat is found left after the 45 s, and a 1:1 call ends then.
  disconnectOnPageLeave: true,
};

/**
 * A shared screen favours detail over motion (§5: `maintain-resolution` worked with the shared
 * tab). For m5-web-meeting's screen share; a camera keeps the browser's balance.
 */
export const SCREEN_PUBLISH_OPTIONS: TrackPublishOptions = {
  source: Track.Source.ScreenShare,
  degradationPreference: 'maintain-resolution',
};

const SOURCES: Readonly<Record<MediaSource, Track.Source>> = {
  microphone: Track.Source.Microphone,
  camera: Track.Source.Camera,
  screen_share: Track.Source.ScreenShare,
};

/** A test rig's switch (localStorage, `'1'`): screen sharing offers this tab only. */
export const SHARE_THIS_TAB_KEY = 'yanki.call.shareThisTab';

/** The library's names of the events the wrapper listens to. */
export const ROOM_EVENTS: Readonly<Record<RoomEventName, RoomEvent>> = {
  signalReconnecting: RoomEvent.SignalReconnecting,
  reconnecting: RoomEvent.Reconnecting,
  reconnected: RoomEvent.Reconnected,
  disconnected: RoomEvent.Disconnected,
  participantConnected: RoomEvent.ParticipantConnected,
  participantDisconnected: RoomEvent.ParticipantDisconnected,
  trackPublished: RoomEvent.TrackPublished,
  trackUnpublished: RoomEvent.TrackUnpublished,
  trackSubscribed: RoomEvent.TrackSubscribed,
  trackUnsubscribed: RoomEvent.TrackUnsubscribed,
  trackMuted: RoomEvent.TrackMuted,
  trackUnmuted: RoomEvent.TrackUnmuted,
  localTrackPublished: RoomEvent.LocalTrackPublished,
  localTrackUnpublished: RoomEvent.LocalTrackUnpublished,
  activeSpeakersChanged: RoomEvent.ActiveSpeakersChanged,
  connectionQualityChanged: RoomEvent.ConnectionQualityChanged,
  audioPlaybackChanged: RoomEvent.AudioPlaybackStatusChanged,
  participantPermissionsChanged: RoomEvent.ParticipantPermissionsChanged,
  participantMetadataChanged: RoomEvent.ParticipantMetadataChanged,
};

/** The library's room seen through the wrapper's seam. */
function adaptRoom(room: Room): LibRoom {
  const local = room.localParticipant;
  return {
    get localParticipant(): LibLocalParticipant {
      return {
        get identity() {
          return local.identity;
        },
        get isSpeaking() {
          return local.isSpeaking;
        },
        get connectionQuality() {
          return local.connectionQuality;
        },
        get permissions() {
          return local.permissions;
        },
        getTrackPublication: (source) => local.getTrackPublication(SOURCES[source]),
        publishTrack: (track, options) =>
          local.publishTrack(
            track as unknown as LocalTrack,
            // A shared screen keeps its resolution (m5-web-meeting).
            options?.source === 'screen_share'
              ? SCREEN_PUBLISH_OPTIONS
              : options?.source === undefined
                ? undefined
                : { source: SOURCES[options.source] },
          ),
        unpublishTrack: (track, stop) => local.unpublishTrack(track as unknown as LocalTrack, stop),
      };
    },
    get remoteParticipants() {
      return new Map(
        [...room.remoteParticipants].map(([identity, participant]) => [
          identity,
          {
            identity: participant.identity,
            get isSpeaking() {
              return participant.isSpeaking;
            },
            get connectionQuality() {
              return participant.connectionQuality;
            },
            getTrackPublication: (source: MediaSource) =>
              participant.getTrackPublication(SOURCES[source]),
          },
        ]),
      );
    },
    get canPlaybackAudio() {
      return room.canPlaybackAudio;
    },
    connect: (url, token) => room.connect(url, token, { autoSubscribe: true }),
    disconnect: (stopTracks) => room.disconnect(stopTracks),
    startAudio: () => room.startAudio(),
    switchActiveDevice: (kind, deviceId) => room.switchActiveDevice(kind, deviceId),
    on(event, listener) {
      room.on(ROOM_EVENTS[event], listener);
    },
    off(event, listener) {
      room.off(ROOM_EVENTS[event], listener);
    },
  };
}

/** The library whose rooms keep trying by `nodeAway`, as in `reconnect.ts`. */
const libraryFor = (nodeAway: () => boolean): MediaLibrary => ({
  createRoom: (speaker) =>
    adaptRoom(
      new Room({
        ...ROOM_OPTIONS,
        reconnectPolicy: keepTrying(nodeAway),
        ...(speaker === undefined ? {} : { audioOutput: { deviceId: speaker } }),
      }),
    ),
  createMicrophone: async (deviceId) =>
    await createLocalAudioTrack({
      ...ROOM_OPTIONS.audioCaptureDefaults,
      ...(deviceId === undefined ? {} : { deviceId }),
    }),
  createCamera: async (deviceId) =>
    await createLocalVideoTrack({
      ...CAMERA_CAPTURE,
      ...(deviceId === undefined ? {} : { deviceId }),
    }),
  // §5: the video of the surface the person picks, never its sound (not seen working). The
  // flows' rig sets `SHARE_THIS_TAB_KEY` so that a test shares its own tab and never a screen
  // (docs/m5-plan.md P8; with `--auto-accept-this-tab-capture`, docs/spike-media.md §9).
  async createScreen() {
    const thisTab = localStorage.getItem(SHARE_THIS_TAB_KEY) === '1';
    const tracks = await createLocalScreenTracks({
      audio: false,
      resolution: ScreenSharePresets.h1080fps15.resolution,
      contentHint: 'detail',
      ...(thisTab ? { preferCurrentTab: true } : {}),
    });
    const video = tracks.find((track) => track.kind === Track.Kind.Video);
    for (const track of tracks) if (track !== video) track.stop();
    if (video === undefined) throw new Error('no screen');
    return video;
  },
  analyse(track) {
    if (typeof AudioContext === 'undefined') return null;
    const made = createAudioAnalyser(track as unknown as LocalAudioTrack, { cloneTrack: true });
    return { level: () => made.calculateVolume(), cleanup: () => void made.cleanup() };
  },
});

/**
 * The library for a room outside a call window: its rooms try ten times and give up, whatever the
 * node does. The product makes none (a call's room comes from `createCallMedia`); the flows take
 * it from this chunk to try a token with the page's own library (`pageLibrary`,
 * e2e/flows/meetings.ts) and find it by its functions: keep it the one such export.
 */
export const livekitLibrary: MediaLibrary = libraryFor(() => false);

/** The call's media over the library (`callMedia.ts`). */
export function createCallMedia({
  nodeAway,
  ...options
}: Omit<CallMediaOptions, 'library'> & {
  /** The page has no open connection to the Yanki node now (`reconnect.ts`). */
  readonly nodeAway: () => boolean;
}): CallMediaSession {
  return createCallMediaSession({ ...options, library: libraryFor(nodeAway) });
}
