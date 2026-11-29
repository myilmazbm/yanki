import type { TimerHandle, TimerHost } from '../time.js';

/** One re-armable timeout on a {@link TimerHost}. Arming it again replaces the pending one. */
export class OneShotTimer {
  private pending: { handle: TimerHandle } | null = null;

  constructor(private readonly timers: TimerHost) {}

  get armed(): boolean {
    return this.pending !== null;
  }

  arm(delayMs: number, run: () => void): void {
    this.clear();
    const slot: { handle: TimerHandle } = { handle: undefined };
    slot.handle = this.timers.setTimeout(
      () => {
        if (this.pending === slot) this.pending = null;
        run();
      },
      Math.max(0, delayMs),
    );
    this.pending = slot;
  }

  clear(): void {
    if (this.pending === null) return;
    this.timers.clearTimeout(this.pending.handle);
    this.pending = null;
  }
}
