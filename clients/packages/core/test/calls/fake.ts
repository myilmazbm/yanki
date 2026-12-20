import type { CallParticipant, CallsClient } from '../../src/calls/client.js';
import type {
  CallEntry,
  CallLimits,
  CallMediaPort,
  CallMediaSignal,
  CallOutReason,
  CallProblem,
  CallResult,
  CallsClientEvents,
  CallsState,
  CallView,
  CurrentCall,
} from '../../src/calls/types.js';
import { createEmitter } from '../../src/events.js';

/**
 * `@yanki/core/testing/calls`: a fake {@link CallsClient} for interface tests (m5-web-ring,
 * m5-web-surfaces, m5-web-call, m5-web-meeting). It holds a picture the test stages (a ring, a ring
 * that ends, a live call in a conversation, the seat lost, every refusal) and records what the
 * interface asked for. It has no clock and no server: a ring ends when the test says so, exactly
 * as the real entry tells an interface (the `ringing` flag turns false); an interface must never
 * time a ring itself.
 */

/** What a staged call may say; everything else takes the defaults of a 1:1 call. */
export type StagedCall = Partial<CallView> & { id: string };

/** One request the interface made. */
export interface FakeCallRequest {
  method: keyof CallsClient;
  args: unknown[];
}

const LIMITS: CallLimits = { ringSeconds: 30, ringMaxMembers: 8, maxCallParticipants: 50 };

export class FakeCallsClient implements CallsClient {
  /** Every request, in order. */
  readonly requests: FakeCallRequest[] = [];
  /** Every media signal the interface reported. */
  readonly signals: CallMediaSignal[] = [];
  /** The attached media port (the interface's), if any. */
  port: CallMediaPort | null = null;
  disposed = false;
  private readonly events = createEmitter<CallsClientEvents>();
  private readonly held = new Map<string, CallView>();
  /** Calls whose ring ended by its time or a cancel, as a late request reads them (P17). */
  private readonly over = new Map<string, CallView>();
  private readonly refusals = new Map<string, CallProblem>();
  private readonly participants = new Map<string, CallParticipant[]>();
  private available = true;
  private limits: CallLimits | undefined = LIMITS;
  private current: CurrentCall | null = null;
  private snapshot: CallsState | null = null;

  // ---- staging -------------------------------------------------------------------------------

  /** Calls available (level 5 with media) or not. */
  setAvailable(available: boolean, limits: CallLimits | undefined = LIMITS): void {
    this.available = available;
    this.limits = available ? limits : undefined;
    this.changed();
  }

  /** A call that rings for the person (a 1:1 call unless `call` says otherwise). */
  ring(call: StagedCall): CallView {
    return this.put({ kind: 'direct', state: 'ringing', me: 'ringing', ringing: true, ...call });
  }

  /**
   * The ring stops: its time passed, another device answered, it was declined or cancelled. As the
   * real entry ends it: a 1:1 call (or a group call nobody answered) leaves the list; a group call
   * that somebody answered stays `active`, with the person's own place (`missed`) and "join"
   * offered; a declined group call stays while it goes on for the others (`declined`, "join").
   */
  stopRinging(
    id: string,
    why: 'deadline' | 'answered-elsewhere' | 'declined' | 'cancelled' = 'deadline',
  ): void {
    const call = this.held.get(id);
    if (call === undefined) return;
    const goesOn = call.kind === 'group' && call.state === 'active';
    const goesOnDeclined = call.kind === 'group' && call.state !== 'ended';
    if (why === 'cancelled') {
      this.held.delete(id);
      const ended = {
        ...call,
        ringing: false,
        state: 'ended' as const,
        me: 'missed' as const,
        outcome: 'cancelled' as const,
      };
      this.over.set(id, ended);
      this.emitMissed(ended);
    } else if (why === 'answered-elsewhere') {
      this.put({ ...call, ringing: false, me: 'joined', elsewhere: true, state: 'active' });
    } else if (why === 'declined') {
      if (goesOnDeclined)
        this.put({ ...call, ringing: false, silent: false, me: 'declined', canJoin: true });
      else this.held.delete(id);
    } else {
      const missed = { ...call, ringing: false, silent: false, me: 'missed' as const };
      if (goesOn) {
        this.put({ ...missed, canJoin: true });
        this.emitMissed({ ...missed, canJoin: true });
      } else {
        this.held.delete(id);
        const ended = { ...missed, state: 'ended' as const, outcome: 'missed' as const };
        this.over.set(id, { ...ended, canJoin: false });
        this.emitMissed({ ...ended, canJoin: false });
      }
    }
    this.changed();
  }

  /** A live call of a conversation the person does not take part in (the banner, T11). */
  live(call: StagedCall & { conversationId: string }): CallView {
    return this.put({ kind: 'group', state: 'active', me: 'none', canJoin: true, ...call });
  }

  /**
   * This device is in `id` (as after a join unless `via` says otherwise: an accept is `answer`);
   * `beganAt` is the call's start on the monotonic clock (`performance.now()`).
   */
  enter(
    id: string,
    call: Partial<CallView> = {},
    seat: { via?: CallEntry; beganAt?: number } = {},
  ): CallView {
    const view = this.put({
      ...(this.held.get(id) ?? { kind: 'direct' }),
      ...call,
      id,
      state: 'active',
      me: 'joined',
      ringing: false,
      here: true,
      elsewhere: false,
      canJoin: false,
    });
    this.current = {
      call: view,
      via: seat.via ?? 'join',
      locating: false,
      ...(seat.beganAt === undefined ? {} : { beganAt: seat.beganAt }),
    };
    this.changed();
    return view;
  }

  /** The device is out of its call: ended, continued elsewhere, removed, signed out. */
  out(reason: CallOutReason): void {
    if (this.current === null) return;
    const call = { ...this.current.call, here: false, elsewhere: reason === 'elsewhere' };
    if (reason === 'ended') this.held.delete(call.id);
    else this.held.set(call.id, call);
    this.current = { call, via: this.current.via, out: reason, locating: false };
    this.changed();
  }

  /** The media is being re-placed (T6). */
  setLocating(locating: boolean): void {
    if (this.current === null) return;
    this.current = { ...this.current, locating };
    this.changed();
  }

  /** A call is over for the person (it leaves every list). */
  close(id: string): void {
    this.held.delete(id);
    if (this.current?.call.id === id && this.current.out === undefined) this.out('ended');
    this.changed();
  }

  /** The participants `read(id)` answers with (a meeting's list, m5-web-meeting). */
  setParticipants(id: string, participants: CallParticipant[]): void {
    this.participants.set(id, participants);
  }

  /** The next request named `method` is refused with `problem` (accept, start, join, …). */
  refuseNext(method: keyof CallsClient, problem: CallProblem): void {
    this.refusals.set(method, problem);
  }

  // ---- CallsClient ---------------------------------------------------------------------------

  on: CallsClient['on'] = (event, listener) => this.events.on(event, listener);
  once: CallsClient['once'] = (event, listener) => this.events.once(event, listener);
  off: CallsClient['off'] = (event, listener) => {
    this.events.off(event, listener);
  };
  listenerCount: CallsClient['listenerCount'] = (event) => this.events.listenerCount(event);

  getState(): CallsState {
    if (this.snapshot !== null) return this.snapshot;
    const calls = [...this.held.values()];
    const state: { -readonly [K in keyof CallsState]: CallsState[K] } = {
      available: this.available && !this.disposed,
      calls,
      ringing: calls.filter((c) => c.ringing),
      current: this.current,
    };
    if (this.limits !== undefined) state.limits = this.limits;
    this.snapshot = state;
    return state;
  }

  subscribe(listener: () => void): () => void {
    return this.events.on('changed', listener);
  }

  start(conversationId: string, mode: 'ring' | 'meeting', options?: { webinar?: boolean }) {
    return this.request('start', [conversationId, mode, options], () => {
      const id = `fake-call-${(this.requests.length + 1).toString()}`;
      return this.enter(
        id,
        {
          conversationId,
          kind: mode === 'meeting' ? 'meeting' : 'direct',
          startedByMe: true,
          canEnd: true,
          webinar: options?.webinar === true,
        },
        { via: mode },
      );
    });
  }
  createMeeting(options?: { title?: string; webinar?: boolean }) {
    return this.request('createMeeting', [options], () => {
      const id = `fake-meeting-${(this.requests.length + 1).toString()}`;
      return this.enter(
        id,
        {
          kind: 'meeting',
          startedByMe: true,
          role: 'host',
          canEnd: true,
          ...(options?.title === undefined ? {} : { title: options.title }),
        },
        { via: 'meeting' },
      );
    });
  }
  accept(callId: string) {
    return this.request('accept', [callId], () => this.enter(callId, {}, { via: 'answer' }));
  }
  join(callId: string, options?: { secret?: string }) {
    return this.request('join', [callId, options], () => this.enter(callId));
  }
  decline(callId: string) {
    return this.request('decline', [callId], () => this.declined(callId));
  }
  cancel(callId: string) {
    return this.request('cancel', [callId], () => this.closed(callId, 'cancelled'));
  }
  leave(callId: string) {
    return this.request('leave', [callId], () => {
      // The protocol's leave: on a ringing row it is a decline (the hang-up key declines a ringing
      // call); on a row whose ring is over (missed, declined, or a call that ended) it changes
      // nothing and answers the present state (P17).
      const over = this.over.get(callId);
      if (over !== undefined) return over;
      const held = this.held.get(callId);
      if (held?.me === 'ringing') return this.declined(callId);
      if (held?.me === 'missed' || held?.me === 'declined') return held;
      return this.closed(callId, 'completed');
    });
  }
  end(callId: string) {
    return this.request('end', [callId], () => this.closed(callId, 'completed'));
  }
  async read(callId: string): Promise<CallResult & { participants?: CallParticipant[] }> {
    const result = await this.request(
      'read',
      [callId],
      () => this.held.get(callId) ?? this.staged(callId),
    );
    const participants = this.participants.get(callId);
    return result.ok && participants !== undefined ? { ...result, participants } : result;
  }
  refresh(): Promise<void> {
    this.requests.push({ method: 'refresh', args: [] });
    return Promise.resolve();
  }
  mute(callId: string, userId: string) {
    return this.request('mute', [callId, userId], () => this.staged(callId));
  }
  remove(callId: string, userId: string) {
    return this.request('remove', [callId, userId], () => this.staged(callId));
  }
  setCohost(callId: string, userId: string, cohost: boolean) {
    return this.request('setCohost', [callId, userId, cohost], () => this.staged(callId));
  }

  attachMedia(port: CallMediaPort): () => void {
    this.port = port;
    return () => {
      if (this.port === port) this.port = null;
    };
  }
  mediaSignal(signal: CallMediaSignal): void {
    this.signals.push(signal);
  }
  dismiss(): void {
    if (this.current?.out === undefined) return;
    this.current = null;
    this.changed();
  }
  dispose(options?: { leave?: boolean }): Promise<void> {
    this.requests.push({ method: 'dispose', args: [options] });
    this.disposed = true;
    this.held.clear();
    this.over.clear();
    if (this.current !== null && this.current.out === undefined)
      this.current = { ...this.current, out: 'signed-out' };
    this.changed();
    return Promise.resolve();
  }

  // ---- internals -----------------------------------------------------------------------------

  private request(
    method: keyof CallsClient,
    args: unknown[],
    succeed: () => CallView,
  ): Promise<CallResult> {
    this.requests.push({ method, args });
    const problem = this.refusals.get(method);
    if (problem !== undefined) {
      this.refusals.delete(method);
      return Promise.resolve({ ok: false, problem });
    }
    if (!this.available || this.disposed)
      return Promise.resolve({ ok: false, problem: 'unavailable' });
    return Promise.resolve({ ok: true, call: succeed() });
  }

  private declined(callId: string): CallView {
    // P17: a decline after the person's ring stopped (its time passed, the caller gave up)
    // finds the row missed and changes nothing; it answers the present state.
    const over = this.over.get(callId);
    if (over !== undefined) return over;
    const held = this.held.get(callId);
    if (held?.me === 'missed') return held;
    const call = held ?? this.staged(callId);
    const declined = { ...call, ringing: false, silent: false, me: 'declined' as const };
    // A group call goes on for the others (the banner offers "join"; the fake assumes another
    // member still rings or answered); a 1:1 call ends with the decline.
    const goesOn = call.kind === 'group' && call.state !== 'ended';
    if (goesOn) this.put({ ...declined, canJoin: true });
    else this.held.delete(callId);
    this.changed();
    return goesOn
      ? { ...declined, canJoin: true }
      : { ...declined, state: 'ended' as const, outcome: 'declined' as const, canJoin: false };
  }

  private closed(callId: string, outcome: 'completed' | 'cancelled'): CallView {
    const call = {
      ...(this.held.get(callId) ?? this.staged(callId)),
      state: 'ended' as const,
      outcome,
    };
    this.held.delete(callId);
    if (this.current?.call.id === callId) this.current = null;
    this.changed();
    return call;
  }

  private staged(id: string): CallView {
    return this.complete({ id });
  }

  private complete(call: StagedCall): CallView {
    return {
      kind: 'direct',
      state: 'active',
      startedBy: '00000000-0000-7000-8000-000000000001',
      startedByMe: false,
      me: 'none',
      ringing: false,
      silent: false,
      here: false,
      elsewhere: false,
      canJoin: false,
      canCancel: false,
      canEnd: false,
      webinar: false,
      ...call,
    };
  }

  private put(call: StagedCall): CallView {
    const view = this.complete(call);
    // A call staged again (a test that reuses an id it ended) is live again: its ended view goes.
    this.over.delete(view.id);
    this.held.set(view.id, view);
    this.changed();
    return view;
  }

  private emitMissed(call: CallView): void {
    this.events.emit('missed', call);
  }

  private changed(): void {
    this.snapshot = null;
    this.events.emit('changed');
  }
}

/** A fresh {@link FakeCallsClient}. */
export function createFakeCallsClient(): FakeCallsClient {
  return new FakeCallsClient();
}
