// The narrow seam between the call's media wrapper (`callMedia.ts`) and the media library
// (`livekit-client`, adapted in `media.ts`): only what the wrapper uses, so a unit test can stand a
// fake library behind it. Nothing here imports the library; types only.

/** A track the library made (local) or received (remote). */
export interface LibTrack {
  readonly kind: string;
  /** The library's own element binding: adaptive stream watches the element's size and visibility. */
  attach(element?: HTMLMediaElement): HTMLMediaElement;
  detach(element?: HTMLMediaElement): HTMLMediaElement | HTMLMediaElement[];
}

/** This device or none (it rejects when the device cannot be opened). */
export interface ExactDevice {
  readonly exact: string;
}

/** A track of this device (microphone or camera). */
export interface LibLocalTrack extends LibTrack {
  readonly isMuted: boolean;
  readonly mediaStreamTrack: MediaStreamTrack;
  mute(): Promise<unknown>;
  /** Turns a muted track on again (a camera is opened again: it was stopped while off). */
  unmute(): Promise<unknown>;
  /**
   * Opens another device in place of this one, with the same options; a publication keeps sending
   * the new one. A muted track captures nothing now and opens the device when it is turned on.
   * `exact`: for a bare id, which only prefers the device, Chromium opens the default microphone.
   * A bare `default` is the system's default device.
   */
  setDeviceId(deviceId: ExactDevice | 'default'): Promise<boolean>;
  stop(): void;
  on(event: LocalTrackEventName, listener: () => void): unknown;
  off(event: LocalTrackEventName, listener: () => void): unknown;
}

/**
 * A local track's events the wrapper follows: muted and unmuted (also by the server), ended (the
 * device went away), restarted (the track captures again, also after the library's own restart).
 */
export type LocalTrackEventName = 'muted' | 'unmuted' | 'ended' | 'restarted';

export interface LibPublication {
  /** Set once the server acknowledged the publication. */
  readonly trackSid: string;
  readonly isMuted: boolean;
  readonly track?: LibTrack | undefined;
  /**
   * A remote publication: this device wants it (every one does until told otherwise: the room
   * subscribes to everything, `autoSubscribe`). m5-web-meeting turns off what is not on screen.
   */
  readonly isDesired?: boolean;
  /** A remote publication: subscribe or not (each call is a message to the server). */
  setSubscribed?(subscribed: boolean): void;
}

export interface LibParticipant {
  readonly identity: string;
  readonly isSpeaking: boolean;
  /** `excellent` | `good` | `poor` | `lost` | `unknown`. */
  readonly connectionQuality: string;
  getTrackPublication(source: MediaSource): LibPublication | undefined;
}

export interface LibLocalParticipant extends LibParticipant {
  readonly permissions?:
    { readonly canPublish: boolean; readonly canSubscribe: boolean } | undefined;
  publishTrack(track: LibLocalTrack, options?: { readonly source?: MediaSource }): Promise<unknown>;
  /**
   * The room lets go of the track: its publication and its sender. The library does this part
   * before its first wait unless a publication of the track is still on its way.
   */
  unpublishTrack(track: LibLocalTrack, stopOnUnpublish?: boolean): Promise<unknown>;
}

/** One connection to one room (a new pair is a new room object). */
export interface LibRoom {
  readonly localParticipant: LibLocalParticipant;
  readonly remoteParticipants: ReadonlyMap<string, LibParticipant>;
  /** False while the browser refuses to play the room's audio without a gesture. */
  readonly canPlaybackAudio: boolean;
  /** Resolves once joined; rejects when the library could not join. */
  connect(url: string, token: string): Promise<void>;
  /** `stopTracks: false`: the local tracks outlive the room (they move with the call). */
  disconnect(stopTracks: boolean): Promise<void>;
  startAudio(): Promise<void>;
  switchActiveDevice(kind: MediaDeviceKind, deviceId: string): Promise<boolean>;
  on(event: RoomEventName, listener: (...args: never[]) => void): unknown;
  off(event: RoomEventName, listener: (...args: never[]) => void): unknown;
}

/** The library's track sources the wrapper uses (`Track.Source`). */
export type MediaSource = 'microphone' | 'camera' | 'screen_share';

/**
 * The room events the wrapper listens to, by the library's own names.
 */
export type RoomEventName =
  | 'signalReconnecting'
  | 'reconnecting'
  | 'reconnected'
  | 'disconnected'
  | 'participantConnected'
  | 'participantDisconnected'
  | 'trackPublished'
  | 'trackUnpublished'
  | 'trackSubscribed'
  | 'trackUnsubscribed'
  | 'trackMuted'
  | 'trackUnmuted'
  | 'localTrackPublished'
  | 'localTrackUnpublished'
  | 'activeSpeakersChanged'
  | 'connectionQualityChanged'
  | 'audioPlaybackChanged'
  | 'participantPermissionsChanged'
  /**
   * A participant's metadata changed: `(previous: string | undefined, participant: { identity })`,
   * `previous` undefined for the first value a session learns. The wrapper follows only this
   * device's own (P50: the server's signal that the person's role changed).
   */
  | 'participantMetadataChanged';

/** What the wrapper asks of the library. */
export interface MediaLibrary {
  /** A room with the product's options (T17, `media.ts`); `speaker` is the chosen output. */
  createRoom(speaker: string | undefined): LibRoom;
  /** A bare id that cannot be opened gives way to the default device; an `ExactDevice` does not. */
  createMicrophone(deviceId: string | ExactDevice | undefined): Promise<LibLocalTrack>;
  createCamera(deviceId: string | ExactDevice | undefined): Promise<LibLocalTrack>;
  /**
   * The browser's screen picker (m5-web-meeting): the shared surface's video, without its sound
   * (the study did not see a shared tab's sound work, docs/spike-media.md §5). Rejects when the
   * person cancels the picker (`NotAllowedError`) or the platform cannot share.
   */
  createScreen(): Promise<LibLocalTrack>;
  /** The microphone's level, 0 to 1; `null` where the platform has no Web Audio. */
  analyse(track: LibLocalTrack): { level(): number; cleanup(): void } | null;
}
