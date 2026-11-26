// Frame clock and recorder. Frame timing comes from the browser itself (requestAnimationFrame
// timestamps, Long Animation Frames API); React is not involved.
//
// The measurement runs the browser without its frame-rate limit (no display vsync, see
// docs/spike-c-message-list.md section 2), so rAF fires as soon as the previous frame is done.
// A virtual 60 Hz vsync is laid over that: a frame "starts" at the first rAF at or after each
// 16.7 ms boundary, and every scroll step, probe and recorded stamp happens on those frames.
// An interval between two virtual frames longer than 16.7 ms therefore means the work of the
// frame in between did not fit. On a real 60/120 Hz display the same code simply follows vsync.

export const FRAME_MS = 1000 / 60;
/** rAF may arrive a little before a boundary on a real display (vsync jitter). */
const SLACK_MS = 2;

type Listener = (stamp: number) => void;

/** Virtual 60 Hz frame clock; runs only while someone listens. */
class VirtualVsync {
  private readonly listeners = new Set<Listener>();
  private running = false;
  private origin = 0;
  private next = 0;
  private parity = false;
  private marker: HTMLElement | null = null;

  subscribe(listener: Listener): () => void {
    this.listeners.add(listener);
    if (!this.running) this.begin();
    return () => {
      this.listeners.delete(listener);
    };
  }

  frame(): Promise<number> {
    return new Promise((resolve) => {
      const off = this.subscribe((stamp) => {
        off();
        resolve(stamp);
      });
    });
  }

  private begin(): void {
    if (this.marker === null) {
      // A 1 px compositor-only change per rAF keeps the unthrottled browser producing frames
      // back to back even when the page is otherwise idle, so the clock has fine resolution.
      this.marker = document.createElement('div');
      this.marker.style.cssText = 'position:fixed;left:0;top:0;width:1px;height:1px;';
      document.body.append(this.marker);
    }
    this.running = true;
    this.origin = performance.now();
    this.next = this.origin + FRAME_MS;
    requestAnimationFrame(this.tick);
  }

  private readonly tick = (stamp: number): void => {
    if (this.listeners.size === 0) {
      this.running = false;
      return;
    }
    this.parity = !this.parity;
    if (this.marker !== null) this.marker.style.transform = this.parity ? 'translateX(1px)' : '';
    if (stamp >= this.next - SLACK_MS) {
      const from = Math.max(stamp, this.next);
      this.next = this.origin + (Math.floor((from - this.origin) / FRAME_MS + 1e-6) + 1) * FRAME_MS;
      for (const listener of [...this.listeners]) listener(stamp);
    }
    requestAnimationFrame(this.tick);
  };
}

export const vsync = new VirtualVsync();

export interface LongFrame {
  readonly start: number;
  readonly duration: number;
  readonly blockingDuration: number;
  readonly styleAndLayout: number;
  readonly scripts: readonly {
    readonly invoker: string;
    readonly source: string;
    readonly duration: number;
  }[];
}

export interface FrameRecording {
  /** Virtual frame start times, ms. */
  readonly stamps: readonly number[];
  readonly maxDomNodes: number;
  readonly maxRows: number;
  readonly longFrames: readonly LongFrame[];
  /**
   * While scrolling: largest frame-to-frame movement of a visible row beyond the scroll step
   * itself, px. Non-zero means content visibly jumped (e.g. a late size correction).
   */
  readonly maxJumpPx: number;
  /** Frames in which such a jump exceeded 1 px. */
  readonly jumpFrames: number;
  /** The first jumps over 1 px: when, how far, and the height of the row that moved. */
  readonly jumps: readonly {
    readonly t: number;
    readonly px: number;
    readonly rowHeight: number;
  }[];
}

interface LoafScript {
  readonly invoker?: string;
  readonly sourceURL?: string;
  readonly sourceFunctionName?: string;
  readonly duration: number;
}
interface LoafEntry extends PerformanceEntry {
  readonly blockingDuration?: number;
  readonly styleAndLayoutStart?: number;
  readonly scripts?: readonly LoafScript[];
}

export interface ScrollDrive {
  readonly scroller: HTMLElement;
  /** Signed: negative scrolls up. */
  readonly pxPerSecond: number;
}

/** A row near the middle of the viewport, so it stays visible for a while in either direction. */
function pickRow(scroller: HTMLElement, viewTop: number): Element | null {
  const middle = scroller.clientHeight / 3;
  for (const element of scroller.querySelectorAll('[data-item-index]')) {
    if (element.getBoundingClientRect().top - viewTop >= middle) return element;
  }
  return null;
}

export class FrameRecorder {
  private stamps: number[] = [];
  private longFrames: LongFrame[] = [];
  private maxDomNodes = 0;
  private maxRows = 0;
  private maxJumpPx = 0;
  private jumpFrames = 0;
  private jumps: { t: number; px: number; rowHeight: number }[] = [];
  private off: (() => void) | null = null;
  private readonly root: HTMLElement;

  constructor(root: HTMLElement) {
    this.root = root;
    if (PerformanceObserver.supportedEntryTypes.includes('long-animation-frame')) {
      new PerformanceObserver((list) => {
        if (this.off === null) return;
        for (const entry of list.getEntries() as LoafEntry[]) {
          const end = entry.startTime + entry.duration;
          this.longFrames.push({
            start: entry.startTime,
            duration: entry.duration,
            blockingDuration: entry.blockingDuration ?? 0,
            styleAndLayout:
              entry.styleAndLayoutStart !== undefined && entry.styleAndLayoutStart > 0
                ? end - entry.styleAndLayoutStart
                : 0,
            scripts: (entry.scripts ?? []).map((s) => ({
              invoker: s.invoker ?? '',
              source: `${s.sourceFunctionName ?? ''}@${s.sourceURL ?? ''}`,
              duration: s.duration,
            })),
          });
        }
      }).observe({ type: 'long-animation-frame', buffered: false });
    }
  }

  /** Record virtual frames; optionally scroll at a constant speed, one step per frame. */
  start(drive?: ScrollDrive): void {
    this.off?.();
    this.stamps = [];
    this.longFrames = [];
    this.maxDomNodes = 0;
    this.maxRows = 0;
    this.maxJumpPx = 0;
    this.jumpFrames = 0;
    this.jumps = [];
    let last = -1;
    let remainder = 0;
    let tracked: Element | null = null;
    let trackedTop = 0;
    let applied = 0;
    this.off = vsync.subscribe((stamp) => {
      if (drive !== undefined) {
        const { scroller } = drive;
        const viewTop = scroller.getBoundingClientRect().top;
        // Where the row we followed is now, against where the last scroll step put it.
        if (tracked?.isConnected === true) {
          const top = tracked.getBoundingClientRect().top - viewTop;
          const jump = Math.abs(top - (trackedTop - applied));
          if (jump > this.maxJumpPx) this.maxJumpPx = jump;
          if (jump > 1) {
            this.jumpFrames++;
            if (this.jumps.length < 100) {
              this.jumps.push({
                t: stamp,
                px: top - (trackedTop - applied),
                rowHeight: tracked.clientHeight,
              });
            }
          }
          trackedTop = top;
          if (top < 0 || top > scroller.clientHeight * 0.75) tracked = null;
        } else {
          tracked = null;
        }
        if (tracked === null) {
          tracked = pickRow(scroller, viewTop);
          if (tracked !== null) trackedTop = tracked.getBoundingClientRect().top - viewTop;
        }
        applied = 0;
        if (last >= 0) {
          // Time-based like a scroll animation: a late frame scrolls further.
          const delta = (drive.pxPerSecond * (stamp - last)) / 1000 + remainder;
          const whole = Math.trunc(delta);
          remainder = delta - whole;
          const before = scroller.scrollTop;
          if (whole !== 0) scroller.scrollBy(0, whole);
          applied = scroller.scrollTop - before;
        }
      }
      last = stamp;
      if (this.stamps.push(stamp) % 10 === 1) this.sample();
    });
  }

  stop(): FrameRecording {
    this.off?.();
    this.off = null;
    this.sample();
    return {
      stamps: this.stamps,
      maxDomNodes: this.maxDomNodes,
      maxRows: this.maxRows,
      longFrames: this.longFrames,
      maxJumpPx: this.maxJumpPx,
      jumpFrames: this.jumpFrames,
      jumps: this.jumps,
    };
  }

  private sample(): void {
    const nodes = this.root.getElementsByTagName('*').length;
    const rows = this.root.querySelectorAll('[data-item-index]').length;
    if (nodes > this.maxDomNodes) this.maxDomNodes = nodes;
    if (rows > this.maxRows) this.maxRows = rows;
  }
}
