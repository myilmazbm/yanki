// A fake media library behind the call's wrapper (`room/library.ts`): rooms whose events a test
// raises, local tracks that record what was done to them, publications the "server" holds.
import type {
  LibLocalTrack,
  LibParticipant,
  LibPublication,
  LibRoom,
  LibTrack,
  LocalTrackEventName,
  MediaLibrary,
  MediaSource,
  RoomEventName,
} from '../../src/features/calls/room/library.ts';

type Listener = (...args: never[]) => void;

export class FakeTrack implements LibTrack {
  readonly elements = new Set<HTMLMediaElement>();
  constructor(readonly kind: 'audio' | 'video') {}
  attach(element?: HTMLMediaElement): HTMLMediaElement {
    const target = element ?? document.createElement(this.kind);
    this.elements.add(target);
    return target;
  }
  detach(element?: HTMLMediaElement): HTMLMediaElement {
    if (element !== undefined) this.elements.delete(element);
    return element ?? document.createElement(this.kind);
  }
}

export class FakeLocalTrack extends FakeTrack implements LibLocalTrack {
  isMuted = false;
  stopped = false;
  /** The device went away (`end`); an unmute captures it anew. */
  ended = false;
  deviceId: string | undefined;
  /** The room whose sender carries the track (the library's `track.sender`, shared by rooms). */
  sender: FakeLocalParticipant | undefined;
  /** The group of the device behind the track (the browser's `groupId`). */
  readonly groupId = 'group-1';
  readonly mediaStreamTrack = {
    getSettings: () => ({ deviceId: this.deviceId ?? 'default', groupId: this.groupId }),
  } as MediaStreamTrack;
  /** Every device this track opened again on (`setDeviceId`, or the unmute after it). */
  readonly restarts: (string | undefined)[] = [];
  /** The device a muted track opens when it is turned on (`setDeviceId`). */
  private pending: string | undefined;
  /** The next `unmute` fails with this. */
  unmuteError: unknown;
  /** The next `setDeviceId` of a track that is on fails with this. */
  switchError: Error | undefined;
  private readonly listeners = new Map<string, Set<() => void>>();
  constructor(kind: 'audio' | 'video', deviceId: string | undefined) {
    super(kind);
    this.deviceId = deviceId;
  }
  mute(): Promise<this> {
    // As the library: nothing for a track already muted.
    if (this.isMuted) return Promise.resolve(this);
    this.isMuted = true;
    this.emit('muted');
    return Promise.resolve(this);
  }
  unmute(): Promise<this> {
    // As the library: "Track already unmuted" changes nothing, also for an ended track.
    if (!this.isMuted) return Promise.resolve(this);
    if (this.unmuteError !== undefined) {
      const error: unknown = this.unmuteError;
      this.unmuteError = undefined;
      return Promise.reject(error instanceof Error ? error : new Error('unmute'));
    }
    if (this.ended || this.pending !== undefined) {
      this.ended = false;
      this.deviceId = this.pending ?? this.deviceId;
      this.pending = undefined;
      this.restarts.push(this.deviceId);
      this.emit('restarted');
    }
    this.isMuted = false;
    this.emit('unmuted');
    return Promise.resolve(this);
  }
  /**
   * As the library: a muted track captures the device only when it is turned on; a switch that
   * fails has stopped the old capture, keeps the new device for later and leaves the track unmuted.
   */
  setDeviceId({ exact }: { readonly exact: string }): Promise<boolean> {
    if (this.isMuted) this.pending = exact;
    else if (this.switchError !== undefined) {
      const error = this.switchError;
      this.switchError = undefined;
      this.ended = true;
      this.pending = exact;
      return Promise.reject(error);
    } else {
      this.deviceId = exact;
      this.restarts.push(exact);
      this.ended = false;
      this.emit('restarted');
    }
    return Promise.resolve(true);
  }
  /** As the browser: a track opened without a device id captures the default one. */
  getDeviceId(): Promise<string | undefined> {
    return Promise.resolve(this.deviceId ?? 'default');
  }
  stop(): void {
    this.stopped = true;
  }
  on(event: LocalTrackEventName, listener: () => void): this {
    let set = this.listeners.get(event);
    if (set === undefined) this.listeners.set(event, (set = new Set()));
    set.add(listener);
    return this;
  }
  off(event: LocalTrackEventName, listener: () => void): this {
    this.listeners.get(event)?.delete(listener);
    return this;
  }
  /** The server muted it (a host's mute), the device went away (`ended`), or it was restarted. */
  emit(event: LocalTrackEventName): void {
    for (const listener of [...(this.listeners.get(event) ?? [])]) listener();
  }
  /** The device went away: the track ends, still unmuted (the browser does not mute it). */
  end(): void {
    this.ended = true;
    this.emit('ended');
  }
}

/**
 * A remote publication this device can want or not (m5-web-meeting's subscriptions): it records
 * each change the wrapper asked for.
 */
export class FakeRemotePublication implements LibPublication {
  isDesired = true;
  /** Every `setSubscribed` the wrapper sent, in order. */
  readonly asked: boolean[] = [];
  constructor(
    readonly track: LibTrack,
    public isMuted = false,
    readonly trackSid = 'T',
  ) {}
  setSubscribed(subscribed: boolean): void {
    this.isDesired = subscribed;
    this.asked.push(subscribed);
  }
}

export class FakeParticipant implements LibParticipant {
  isSpeaking = false;
  connectionQuality = 'good';
  readonly publications = new Map<MediaSource, LibPublication>();
  constructor(readonly identity: string) {}
  getTrackPublication(source: MediaSource): LibPublication | undefined {
    return this.publications.get(source);
  }
}

export class FakeLocalParticipant extends FakeParticipant {
  permissions: { canPublish: boolean; canSubscribe: boolean } | undefined = {
    canPublish: true,
    canSubscribe: true,
  };
  /** Publications the server "does not take" (the study's camera that did not come back). */
  ignoreNext = 0;
  readonly published: [LibLocalTrack, MediaSource | undefined][] = [];
  constructor() {
    super('me');
  }
  publishTrack(track: LibLocalTrack, options?: { readonly source?: MediaSource }): Promise<void> {
    this.published.push([track, options?.source]);
    if (this.ignoreNext > 0) {
      this.ignoreNext -= 1;
      return Promise.resolve();
    }
    if (options?.source !== undefined)
      this.publications.set(options.source, {
        trackSid: `TR_${String(this.published.length)}`,
        isMuted: track.isMuted,
        track,
      });
    if (track instanceof FakeLocalTrack) track.sender = this;
    return Promise.resolve();
  }
  /** As the library: the publication goes and the shared track loses its sender. */
  unpublishTrack(track: LibLocalTrack): Promise<void> {
    for (const [source, publication] of this.publications)
      if (publication.track === track) {
        this.publications.delete(source);
        if (track instanceof FakeLocalTrack) track.sender = undefined;
      }
    return Promise.resolve();
  }
}

export class FakeRoom implements LibRoom {
  readonly localParticipant = new FakeLocalParticipant();
  readonly remoteParticipants = new Map<string, FakeParticipant>();
  canPlaybackAudio = true;
  /** What `connect` was given (the library's own copy of the pair). */
  connected: { url: string; token: string } | undefined;
  disconnects: boolean[] = [];
  private readonly listeners = new Map<RoomEventName, Set<Listener>>();
  private settle: { resolve: () => void; reject: (error: unknown) => void } | undefined;

  connect(url: string, token: string): Promise<void> {
    this.connected = { url, token };
    return new Promise((resolve, reject) => {
      this.settle = { resolve, reject };
    });
  }
  /**
   * The join succeeds (or fails with `error`). As livekit-client 2.26.3 does (`connect`'s
   * `failAttempt` -> `handleDisconnect`), a failed join first emits `disconnected` with its reason
   * (`UNKNOWN_REASON`, 0, unless given), then rejects.
   */
  joined(error?: unknown, reason = 0): void {
    if (error === undefined) {
      this.settle?.resolve();
      return;
    }
    this.emit('disconnected', reason);
    this.settle?.reject(error);
  }
  /** The disconnect finishes only when the test says (`finishDisconnect`). */
  holdDisconnect = false;
  private finishing: (() => void) | undefined;
  disconnect(stopTracks: boolean): Promise<void> {
    this.disconnects.push(stopTracks);
    if (!this.holdDisconnect) {
      this.unpublishAll();
      return Promise.resolve();
    }
    return new Promise((resolve) => {
      this.finishing = () => {
        this.unpublishAll();
        resolve();
      };
    });
  }
  finishDisconnect(): void {
    this.finishing?.();
  }
  /** The library's end of a room: every local track still published there is unpublished. */
  private unpublishAll(): void {
    for (const publication of [...this.localParticipant.publications.values()])
      if (publication.track instanceof FakeLocalTrack)
        void this.localParticipant.unpublishTrack(publication.track);
  }
  startAudio(): Promise<void> {
    this.canPlaybackAudio = true;
    return Promise.resolve();
  }
  switchActiveDevice(): Promise<boolean> {
    return Promise.resolve(true);
  }
  on(event: RoomEventName, listener: Listener): this {
    let set = this.listeners.get(event);
    if (set === undefined) this.listeners.set(event, (set = new Set()));
    set.add(listener);
    return this;
  }
  off(event: RoomEventName, listener: Listener): this {
    this.listeners.get(event)?.delete(listener);
    return this;
  }
  /** The library raises `event`. */
  emit(event: RoomEventName, ...args: unknown[]): void {
    for (const listener of [...(this.listeners.get(event) ?? [])])
      (listener as (...a: unknown[]) => void)(...args);
  }
  /** A person who publishes a microphone (and a camera) that this device receives. */
  addRemote(identity: string, camera = false): { audio: FakeTrack; video: FakeTrack } {
    const participant = new FakeParticipant(identity);
    const audio = new FakeTrack('audio');
    const video = new FakeTrack('video');
    participant.publications.set('microphone', new FakeRemotePublication(audio, false, 'A'));
    if (camera)
      participant.publications.set('camera', new FakeRemotePublication(video, false, 'V'));
    this.remoteParticipants.set(identity, participant);
    this.emit('participantConnected');
    this.emit('trackSubscribed', audio);
    return { audio, video };
  }
}

export class FakeLibrary implements MediaLibrary {
  readonly rooms: FakeRoom[] = [];
  readonly tracks: FakeLocalTrack[] = [];
  /** The next microphone, camera or screen fails with this. */
  readonly failNext: {
    microphone?: Error | undefined;
    camera?: Error | undefined;
    screen?: Error | undefined;
  } = {};
  /** The shared screens made (m5-web-meeting). */
  readonly screens: FakeLocalTrack[] = [];
  createRoom(): FakeRoom {
    const room = new FakeRoom();
    this.rooms.push(room);
    return room;
  }
  createMicrophone(deviceId: string | undefined): Promise<FakeLocalTrack> {
    return this.create('microphone', 'audio', deviceId);
  }
  createCamera(deviceId: string | undefined): Promise<FakeLocalTrack> {
    return this.create('camera', 'video', deviceId);
  }
  createScreen(): Promise<FakeLocalTrack> {
    const error = this.failNext.screen;
    if (error !== undefined) {
      this.failNext.screen = undefined;
      return Promise.reject(error);
    }
    const track = new FakeLocalTrack('video', undefined);
    this.screens.push(track);
    return Promise.resolve(track);
  }
  analyse(): { level(): number; cleanup(): void } {
    return { level: () => 0.5, cleanup: () => undefined };
  }
  get room(): FakeRoom {
    const room = this.rooms.at(-1);
    if (room === undefined) throw new Error('no room');
    return room;
  }
  private create(
    kind: 'microphone' | 'camera',
    trackKind: 'audio' | 'video',
    deviceId: string | undefined,
  ): Promise<FakeLocalTrack> {
    const error = this.failNext[kind];
    if (error !== undefined) {
      this.failNext[kind] = undefined;
      return Promise.reject(error);
    }
    const track = new FakeLocalTrack(trackKind, deviceId);
    this.tracks.push(track);
    return Promise.resolve(track);
  }
}
