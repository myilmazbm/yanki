// The page's ring sound (docs/m5-plan.md T13, docs/spike-media.md "Zil ve kendiliğinden çalma"):
// made with Web Audio, no file, no dependency. A calm two-tone pattern every few seconds.
//
// A page the person has not clicked since it loaded may not play (Edge refuses every way, the
// study measured it): the tone tries, never throws, and starts at the person's first click or key
// while the ring still lasts. A click or key that answers or declines (inside a ring's box, or the
// key that moves the focus there) does not start it. Silence is not a failure: the box, the title
// and the notification ring on.
import { isIncomingCallShortcut } from '../../../ui/call/IncomingCall.tsx';

/** What the tone uses of an `AudioContext`. */
export interface AudioContextLike {
  readonly state: string;
  readonly currentTime: number;
  readonly destination: unknown;
  resume(): Promise<void>;
  suspend(): Promise<void>;
  createOscillator(): {
    type: string;
    frequency: { value: number };
    connect(node: unknown): unknown;
    start(when: number): void;
    stop(when: number): void;
  };
  createGain(): {
    gain: {
      setValueAtTime(value: number, at: number): unknown;
      linearRampToValueAtTime(value: number, at: number): unknown;
    };
    connect(node: unknown): unknown;
  };
}

export interface ToneOptions {
  /** A new audio context; `null` where the browser has none. Default the browser's. */
  readonly createContext?: () => AudioContextLike | null;
  /** Where the person's first click or key is heard. Default `window`. */
  readonly target?: Pick<EventTarget, 'addEventListener' | 'removeEventListener'>;
  readonly setInterval?: (run: () => void, ms: number) => () => void;
}

/** The pattern repeats this often. */
const PERIOD_MS = 3_000;
/** Two notes, a fourth apart (C5, F5), each this long, with a short gap. */
const NOTES: readonly (readonly [frequency: number, offset: number])[] = [
  [523.25, 0],
  [698.46, 0.42],
];
const NOTE_S = 0.32;
/** A modest level: the application has no volume setting of its own (the system's applies). */
const LEVEL = 0.18;
const GESTURES = ['pointerdown', 'keydown'] as const;
/** A ring's box (`ui/call/IncomingCall.tsx`): a press there answers or declines. */
const BOX_SELECTOR = '[data-incoming-call]';

/** A gesture that acts on the ring itself: a burst would sound just as it is answered. */
function onTheRing(event: Event): boolean {
  if (typeof KeyboardEvent !== 'undefined' && event instanceof KeyboardEvent) {
    if (isIncomingCallShortcut(event)) return true;
  }
  const target = event.target;
  return (
    typeof Element !== 'undefined' &&
    target instanceof Element &&
    target.closest(BOX_SELECTOR) !== null
  );
}

function browserContext(): AudioContextLike | null {
  const Context = (globalThis as { AudioContext?: new () => AudioContextLike }).AudioContext;
  return Context === undefined ? null : new Context();
}

const defaultInterval = (run: () => void, ms: number): (() => void) => {
  const handle = setInterval(run, ms);
  return () => {
    clearInterval(handle);
  };
};

/** The ring's sound: `start` while the page rings, `stop` when it does not. */
export class RingTone {
  private readonly createContext: () => AudioContextLike | null;
  private readonly target: Pick<EventTarget, 'addEventListener' | 'removeEventListener'>;
  private readonly setInterval: (run: () => void, ms: number) => () => void;
  private context: AudioContextLike | null = null;
  private wanted = false;
  private stopPattern: (() => void) | null = null;
  private listening = false;

  constructor(options: ToneOptions = {}) {
    this.createContext = options.createContext ?? browserContext;
    this.target = options.target ?? window;
    this.setInterval = options.setInterval ?? defaultInterval;
  }

  /** The sound is playing (the browser allowed it). */
  get playing(): boolean {
    return this.stopPattern !== null;
  }

  start(): void {
    if (this.wanted) return;
    this.wanted = true;
    this.tryPlay();
  }

  stop(): void {
    this.wanted = false;
    this.unlisten();
    this.stopPattern?.();
    this.stopPattern = null;
    const context = this.context;
    if (context !== null && context.state === 'running') {
      context.suspend().catch(() => undefined);
    }
  }

  private tryPlay(): void {
    if (!this.wanted || this.stopPattern !== null) return;
    try {
      this.context ??= this.createContext();
      const context = this.context;
      if (context === null) return;
      if (context.state === 'running') {
        this.play(context);
        return;
      }
      // Not allowed yet (no click since the page loaded), or suspended by `stop`: ask, and ask
      // again at the person's next click or key.
      this.listen();
      context.resume().then(
        () => {
          if (context.state === 'running') this.play(context);
        },
        () => undefined,
      );
    } catch {
      // No sound on this page: the ring goes on without it.
    }
  }

  private play(context: AudioContextLike): void {
    if (!this.wanted || this.stopPattern !== null) return;
    this.unlisten();
    const burst = (): void => {
      try {
        const start = context.currentTime + 0.05;
        for (const [frequency, offset] of NOTES) this.note(context, frequency, start + offset);
      } catch {
        // A note that cannot be made is skipped.
      }
    };
    burst();
    this.stopPattern = this.setInterval(burst, PERIOD_MS);
  }

  private note(context: AudioContextLike, frequency: number, at: number): void {
    const oscillator = context.createOscillator();
    const gain = context.createGain();
    oscillator.type = 'sine';
    oscillator.frequency.value = frequency;
    gain.gain.setValueAtTime(0, at);
    gain.gain.linearRampToValueAtTime(LEVEL, at + 0.03);
    gain.gain.setValueAtTime(LEVEL, at + NOTE_S - 0.08);
    gain.gain.linearRampToValueAtTime(0, at + NOTE_S);
    oscillator.connect(gain);
    gain.connect(context.destination);
    oscillator.start(at);
    oscillator.stop(at + NOTE_S + 0.02);
  }

  private readonly onGesture = (event: Event): void => {
    if (onTheRing(event)) return;
    this.tryPlay();
  };

  private listen(): void {
    if (this.listening) return;
    this.listening = true;
    for (const type of GESTURES) this.target.addEventListener(type, this.onGesture, true);
  }

  private unlisten(): void {
    if (!this.listening) return;
    this.listening = false;
    for (const type of GESTURES) this.target.removeEventListener(type, this.onGesture, true);
  }
}
