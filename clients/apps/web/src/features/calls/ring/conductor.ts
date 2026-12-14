// Who rings, and how, on this device (docs/m5-plan.md K8, T13, T14 (a), P10, P13, P16, P26).
//
// The calls entry decides **whether** a call rings (its `ringing` list: the person's own row, the
// server's deadline, another device's answer); nothing here times a ring, compares versions or
// decides that a call ended. This decides **who makes the sound**, once per ring:
// - inside the desktop shell, the shell is asked once (`desktopRing`) and obeyed: when it rings
//   (its notification with Answer and Decline and its own sound), the page shows a silent box and
//   neither plays a sound nor raises a notification; when the page rings, it plays its sound and
//   shows its box, and raises no notification of its own (the shell's message notification cannot
//   be withdrawn when the ring ends: `notices.ts`);
// - in a browser the page rings: its sound (`tone.ts`, when the browser allows it) and, while the
//   person does not see the page, a notification through the application's existing path;
// - a ring the entry marks silent (the person is in another call, K8) shows its box without sound
//   and asks the shell nothing;
// - the shell's events: Answer answers as if pressed here, Decline declines; "not shown" (Windows
//   could not show it) and a press on the notification's body ("open": the window comes up) hand
//   the ring to the page from then on; a notification the person
//   dismissed leaves the ring silent on this device (P26: the box stays, no sound).
// A ring is not a notification in the sense of the application's notification switch: with
// notifications turned off a call still rings (its box, its sound, the shell's incoming-call
// notification); only the browser's notification for a page the person does not see follows the
// switch (`show`), and what a ring shows follows the person's content choice (`RingTexts`).
// The shell is told when each ring ends, every time. A ring ignores the conversation's mute (P16);
// the missed call (P13) respects it and its notification level, once per call on this device, and
// says nothing when the person saw the ring end in the visible tab.
import type { CallProblem, CallsClient, CallsState, CallView } from '@yanki/core/calls';
import type {
  DesktopCallEvent,
  DesktopRingAnswer,
  DesktopRingEndReason,
  DesktopRingRequest,
} from '../../../platform/desktopCall.ts';
import type { Politeness } from '../../../ui/index.ts';
import type { Notice, Shown } from './notices.ts';
import type { TitleMark } from './title.ts';

/** The names a ring is told with (`undefined`: not known in time). */
export interface RingNames {
  readonly caller: string | undefined;
  /** A group call's conversation; absent for a 1:1 call. */
  readonly conversation: string | undefined;
}

/** The texts the conductor needs, in the person's language (the React side makes them). */
export interface RingTexts {
  shell(names: RingNames): Pick<DesktopRingRequest, 'title' | 'body' | 'answer' | 'decline'>;
  ringNotice(names: RingNames): { title: string; body: string };
  missedNotice(names: RingNames): { title: string; body: string };
  /** The tab title's mark. */
  title(names: RingNames | undefined): string;
  readonly answeredElsewhere: string;
  /** The sentence for a refused answer or decline; `null`: nothing to say. */
  problem(problem: CallProblem, action: 'answer' | 'decline'): string | null;
}

/** The desktop shell's ring (`platform/desktopCall.ts`; in a browser it answers "page"). */
export interface ShellRing {
  ring(request: DesktopRingRequest): Promise<DesktopRingAnswer>;
  end(callId: string, reason: DesktopRingEndReason): void;
  events(listener: (event: DesktopCallEvent) => void): () => void;
}

export interface ConductorDeps {
  readonly calls: CallsClient;
  readonly shell: ShellRing;
  readonly tone: { start(): void; stop(): void };
  /** Shows a notification through the application's path (`null`: nothing was shown). */
  readonly show: (notice: Notice) => Promise<Shown | null>;
  /** The person sees the page now (visible and focused; inside the shell, its word). */
  readonly seen: () => boolean;
  readonly onSeenChange: (listener: () => void) => () => void;
  /** The names to tell a ring with: resolved within a short bound, never rejects. */
  readonly names: (call: CallView) => Promise<RingNames>;
  /** A conversation's settings the missed call respects (`undefined`: not known). */
  readonly conversation: (
    conversationId: string,
  ) => { readonly muted: boolean; readonly notifyLevel: string } | undefined;
  /** Read at every use: the language may change during a ring. */
  readonly texts: () => RingTexts;
  readonly title: TitleMark;
  readonly announce: (text: string, politeness: Politeness) => void;
  /** A notification was clicked: the tab comes forward (nothing is answered). */
  readonly focusPage: () => void;
  readonly openConversation: (conversationId: string) => void;
  /** An answer went through: the call belongs to the call window now. */
  readonly onAnswered: (call: CallView) => void;
  readonly setTimer?: (run: () => void, ms: number) => () => void;
}

/** A short note in the stack (what happened to a ring, a refusal). */
export interface RingNote {
  readonly id: number;
  readonly text: string;
}

export interface RingUiState {
  /** Calls whose answer or decline is on its way (the box shows it; presses are ignored). */
  readonly busy: ReadonlySet<string>;
  readonly notes: readonly RingNote[];
}

/** Who makes the sound of a ring: still asking the shell, the shell, the page. */
type Owner = 'asking' | 'shell' | 'page';

interface Ring {
  readonly id: string;
  call: CallView;
  owner: Owner;
  /** The person dismissed the shell's notification (P26), or it went quiet (K8) while the shell rang. */
  hushed: boolean;
  names: RingNames | undefined;
  /** The page's notification for this ring was shown (or found not wanted): once per ring. */
  noticed: boolean;
  shown: Shown | null;
  ended: boolean;
}

/** How long a note stays (it is announced as it appears; a close button ends it earlier). */
const NOTE_MS = 8_000;
const NO_NAMES: RingNames = { caller: undefined, conversation: undefined };
const EMPTY: RingUiState = { busy: new Set(), notes: [] };

const defaultTimer = (run: () => void, ms: number): (() => void) => {
  const handle = setTimeout(run, ms);
  return () => {
    clearTimeout(handle);
  };
};

export class RingConductor {
  private readonly deps: ConductorDeps;
  private readonly rings = new Map<string, Ring>();
  private readonly busy = new Set<string>();
  private readonly declining = new Set<string>();
  private readonly missed = new Set<string>();
  private readonly notices = new Set<Shown>();
  private readonly noteTimers = new Map<number, () => void>();
  private notes: RingNote[] = [];
  private nextNote = 0;
  private snapshot: RingUiState = EMPTY;
  private readonly listeners = new Set<() => void>();
  private offs: (() => void)[] = [];
  private disposed = false;

  constructor(deps: ConductorDeps) {
    this.deps = deps;
  }

  start(): void {
    const { calls } = this.deps;
    this.offs.push(
      calls.subscribe(() => {
        this.reconcile();
      }),
      calls.on('missed', (call) => {
        this.onMissed(call);
      }),
      this.deps.shell.events((event) => {
        this.onShell(event);
      }),
      this.deps.onSeenChange(() => {
        this.update();
      }),
    );
    this.reconcile();
  }

  /** Every ring stops here (the shell is told), the sound and the title's mark go. */
  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    for (const off of this.offs.splice(0)) off();
    for (const ring of this.rings.values()) {
      ring.ended = true;
      this.deps.shell.end(ring.id, 'ended');
      ring.shown?.close();
    }
    this.rings.clear();
    for (const cancel of this.noteTimers.values()) cancel();
    this.noteTimers.clear();
    this.deps.tone.stop();
    this.deps.title.set(null);
  }

  /** Closes every call notification this page showed (the session ended). */
  closeNotices(): void {
    for (const ring of this.rings.values()) {
      ring.shown?.close();
      ring.shown = null;
    }
    for (const shown of this.notices) shown.close();
    this.notices.clear();
  }

  getState = (): RingUiState => this.snapshot;

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  /** Answer (the box's button, or the shell's Answer): through the entry, once at a time. */
  async answer(id: string): Promise<void> {
    if (this.disposed || this.busy.has(id) || !this.rings.has(id)) return;
    this.busy.add(id);
    this.emit();
    const result = await this.deps.calls.accept(id);
    this.busy.delete(id);
    if (this.isDisposed()) return;
    if (result.ok) this.deps.onAnswered(result.call);
    else this.refused(result.problem, 'answer');
    this.emit();
  }

  /** Decline: this device stops at once (the entry); the others with the server's hint. */
  async decline(id: string): Promise<void> {
    if (this.disposed || this.busy.has(id) || !this.rings.has(id)) return;
    this.busy.add(id);
    this.declining.add(id);
    this.emit();
    const result = await this.deps.calls.decline(id);
    this.busy.delete(id);
    if (this.isDisposed()) return;
    if (!result.ok) this.refused(result.problem, 'decline');
    this.emit();
  }

  dismissNote(id: number): void {
    this.noteTimers.get(id)?.();
    this.noteTimers.delete(id);
    const notes = this.notes.filter((note) => note.id !== id);
    if (notes.length === this.notes.length) return;
    this.notes = notes;
    this.emit();
  }

  // ---- the entry's picture -------------------------------------------------------------------

  private reconcile(): void {
    if (this.disposed) return;
    const state = this.deps.calls.getState();
    const ringing = new Set<string>();
    for (const call of state.ringing) {
      ringing.add(call.id);
      const ring = this.rings.get(call.id);
      if (ring === undefined) this.begin(call);
      else ring.call = call;
    }
    for (const ring of [...this.rings.values()]) {
      if (!ringing.has(ring.id)) this.end(ring, state);
    }
    this.update();
  }

  private begin(call: CallView): void {
    const ring: Ring = {
      id: call.id,
      call,
      owner: 'asking',
      hushed: false,
      names: undefined,
      noticed: false,
      shown: null,
      ended: false,
    };
    this.rings.set(call.id, ring);
    void this.decide(ring);
  }

  /** Asks the shell once who rings (a silent ring asks nothing: the page shows it quietly). */
  private async decide(ring: Ring): Promise<void> {
    const names = await this.deps.names(ring.call).catch(() => NO_NAMES);
    if (this.over(ring)) return;
    ring.names = names;
    if (ring.call.silent) {
      ring.owner = 'page';
      this.update();
      return;
    }
    let answer: DesktopRingAnswer;
    try {
      answer = await this.deps.shell.ring({
        callId: ring.id,
        ...this.deps.texts().shell(names),
        video: false,
        // The call view carries no deadline (the entry keeps it): the longest a ring lasts. The
        // shell only lets Windows drop a forgotten notification by then; the page ends every ring.
        remainingMs: (this.deps.calls.getState().limits?.ringSeconds ?? 30) * 1000,
      });
    } catch {
      answer = { owner: 'page', reason: 'error' };
    }
    if (this.over(ring)) return;
    ring.owner = answer.owner;
    this.update();
  }

  private end(ring: Ring, state: CallsState): void {
    ring.ended = true;
    this.rings.delete(ring.id);
    const reason = this.reasonOf(ring.id, state);
    this.deps.shell.end(ring.id, reason);
    ring.shown?.close();
    ring.shown = null;
    if (reason === 'answered-elsewhere') this.note(this.deps.texts().answeredElsewhere, 'polite');
  }

  /** Why a ring ended, as far as this device can tell (the shell only logs it). */
  private reasonOf(id: string, state: CallsState): DesktopRingEndReason {
    const call = state.calls.find((c) => c.id === id);
    if (this.declining.has(id) || call?.me === 'declined') return 'declined';
    // This device's accept took the seat (its hint may come before the answer).
    if (call?.here === true || (this.busy.has(id) && call?.me === 'joined' && !call.elsewhere))
      return 'answered';
    if (call?.elsewhere === true) return 'answered-elsewhere';
    if (call?.me === 'missed') return 'timeout';
    return 'ended';
  }

  /** The sound, the page's notification and the title's mark, from the rings as they are now. */
  private update(): void {
    if (this.disposed) return;
    const seen = this.deps.seen();
    let sound = false;
    for (const ring of this.rings.values()) {
      if (ring.owner === 'shell' && ring.call.silent && !ring.hushed) {
        // The person joined another call while the shell rang this one (K8): its notification and
        // its sound go; the page's box stays, quiet.
        ring.hushed = true;
        this.deps.shell.end(ring.id, 'ended');
      }
      const pageRings = ring.owner === 'page' && !ring.hushed;
      if (pageRings && !ring.call.silent) sound = true;
      if (pageRings && !ring.noticed && !seen && ring.names !== undefined) {
        ring.noticed = true;
        void this.deps
          .show({
            ...this.deps.texts().ringNotice(ring.names),
            tag: ring.id,
            silent: ring.call.silent,
            ring: true,
            // The call view carries no deadline: the longest a ring lasts from now (as the shell's).
            ringEndsAt: Date.now() + (this.deps.calls.getState().limits?.ringSeconds ?? 30) * 1000,
            onClick: () => {
              this.deps.focusPage();
            },
          })
          .then((shown) => {
            // Shown after the ring ended (or the person came back to the page): not kept.
            if (this.over(ring)) shown?.close();
            else ring.shown = shown;
          });
      }
    }
    if (sound) this.deps.tone.start();
    else this.deps.tone.stop();
    const first = this.rings.values().next().value;
    this.deps.title.set(first === undefined ? null : this.deps.texts().title(first.names));
    this.emit();
  }

  // ---- the shell -----------------------------------------------------------------------------

  private onShell(event: DesktopCallEvent): void {
    // The shell names the call as the page gave it (the entry's ids are lower case).
    const id = event.callId;
    const ring = this.rings.get(id);
    switch (event.action) {
      case 'answer':
        void this.answer(id);
        return;
      case 'decline':
        void this.decline(id);
        return;
      case 'not-shown':
        // Windows did not show it: the page rings from now on.
        if (ring?.owner === 'shell') ring.owner = 'page';
        break;
      case 'dismissed':
        // The person (or Windows) put it away: silent on this device; the box stays (P26).
        if (ring !== undefined) ring.hushed = true;
        break;
      case 'open':
        // The person pressed the notification's body: the shell brings the window up as the
        // person's act and its notification no longer rings. The box is there and the page rings
        // on (a press is not a dismissal: only the person's own close leaves it silent, P26).
        if (ring?.owner === 'shell') ring.owner = 'page';
        break;
      case 'leave':
        // The application ends in a moment: the call window leaves its call (`window.tsx`).
        return;
    }
    this.update();
  }

  // ---- the missed call -----------------------------------------------------------------------

  private onMissed(call: CallView): void {
    if (this.disposed || this.missed.has(call.id)) return;
    this.missed.add(call.id);
    // The person saw the ring end here.
    if (this.deps.seen()) return;
    const conversationId = call.conversationId;
    const settings =
      conversationId === undefined ? undefined : this.deps.conversation(conversationId);
    if (settings?.muted === true || settings?.notifyLevel === 'none') return;
    void this.deps
      .names(call)
      .catch(() => NO_NAMES)
      .then((names) =>
        this.isDisposed()
          ? null
          : this.deps.show({
              ...this.deps.texts().missedNotice(names),
              tag: call.id,
              silent: true,
              ring: false,
              // Shown through the worker's registration (web push on), the worker's click opens it.
              ...(conversationId === undefined ? {} : { conversationId }),
              onClick: () => {
                this.deps.focusPage();
                if (conversationId !== undefined) this.deps.openConversation(conversationId);
              },
            }),
      )
      .then((shown) => {
        if (shown === null) return;
        if (this.isDisposed()) shown.close();
        else this.notices.add(shown);
      });
  }

  // ---- notes ---------------------------------------------------------------------------------

  private refused(problem: CallProblem, action: 'answer' | 'decline'): void {
    const text = this.deps.texts().problem(problem, action);
    if (text !== null) this.note(text, 'assertive');
  }

  private note(text: string, politeness: Politeness): void {
    const id = (this.nextNote += 1);
    this.notes = [...this.notes, { id, text }];
    this.deps.announce(text, politeness);
    this.noteTimers.set(
      id,
      (this.deps.setTimer ?? defaultTimer)(() => {
        this.noteTimers.delete(id);
        this.dismissNote(id);
      }, NOTE_MS),
    );
  }

  /** Read anew after an await (the conductor may have been disposed meanwhile). */
  private isDisposed(): boolean {
    return this.disposed;
  }

  /** The ring ended, or the conductor was disposed (read after an await). */
  private over(ring: Ring): boolean {
    return ring.ended || this.disposed;
  }

  private emit(): void {
    this.snapshot = { busy: new Set(this.busy), notes: this.notes };
    for (const listener of [...this.listeners]) listener();
  }
}
