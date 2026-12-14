// A fake media library behind the call's wrapper (`room/library.ts`): rooms whose events a test
// raises, local tracks that record what was done to them, publications the "server" holds.
import type {
  LibLocalTrack,
  LibParticipant,
  LibPublication,
  LibRoom,
  LibTrack,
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
  deviceId: string | undefined;
  readonly mediaStreamTrack = {} as MediaStreamTrack;
  /** The next `unmute` fails with this. */
  unmuteError: unknown;
  private readonly listeners = new Map<string, Set<() => void>>();
  constructor(kind: 'audio' | 'video', deviceId: string | undefined) {
    super(kind);
    this.deviceId = deviceId;
  }
  mute(): Promise<this> {
    this.isMuted = true;
    this.emit('muted');
    return Promise.resolve(this);
  }
  unmute(): Promise<this> {
    if (this.unmuteError !== undefined) {
      const error: unknown = this.unmuteError;
      this.unmuteError = undefined;
      return Promise.reject(error instanceof Error ? error : new Error('unmute'));
    }
    this.isMuted = false;
    this.emit('unmuted');
    return Promise.resolve(this);
  }
  restartTrack(options: { readonly deviceId: string }): Promise<void> {
    this.deviceId = options.deviceId;
    return Promise.resolve();
  }
  stop(): void {
    this.stopped = true;
  }
  on(event: 'muted' | 'unmuted' | 'ended', listener: () => void): this {
    let set = this.listeners.get(event);
    if (set === undefined) this.listeners.set(event, (set = new Set()));
    set.add(listener);
    return this;
  }
  off(event: 'muted' | 'unmuted' | 'ended', listener: () => void): this {
    this.listeners.get(event)?.delete(listener);
    return this;
  }
  /** The server muted it (a host's mute) or the device went away (`ended`). */
  emit(event: 'muted' | 'unmuted' | 'ended'): void {
    for (const listener of [...(this.listeners.get(event) ?? [])]) listener();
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
    return Promise.resolve();
  }
  unpublishTrack(): Promise<void> {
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
  /** The join succeeds (or fails with `error`). */
  joined(error?: unknown): void {
    if (error === undefined) this.settle?.resolve();
    else this.settle?.reject(error);
  }
  disconnect(stopTracks: boolean): Promise<void> {
    this.disconnects.push(stopTracks);
    return Promise.resolve();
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
    participant.publications.set('microphone', { trackSid: 'A', isMuted: false, track: audio });
    if (camera)
      participant.publications.set('camera', { trackSid: 'V', isMuted: false, track: video });
    this.remoteParticipants.set(identity, participant);
    this.emit('participantConnected');
    this.emit('trackSubscribed', audio);
    return { audio, video };
  }
}

export class FakeLibrary implements MediaLibrary {
  readonly rooms: FakeRoom[] = [];
  readonly tracks: FakeLocalTrack[] = [];
  /** The next microphone or camera fails with this. */
  readonly failNext: { microphone?: Error | undefined; camera?: Error | undefined } = {};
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
