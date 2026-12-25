// A call's notifications through the application's path (features/calls/ring/notices.ts): inside
// the desktop shell a ring raises none of the page's own (the shell's message notification could
// not be withdrawn when the ring ends and plays Windows' sound; the shell's incoming-call
// notification is the notification), while the missed call still goes through the shell; in a
// browser a ring's notification is shown as before; the person's switch rules both. While web
// push is on (P38 c) both are shown through the worker's registration, so a push for the same call
// replaces the box instead of standing beside it, and the ring's end closes only the ring's box.
import { afterEach, describe, expect, test, vi } from 'vitest';
import { showNotice } from '../../src/features/calls/ring/notices.ts';
import type { Notice } from '../../src/features/calls/ring/notices.ts';
import { registerNoticeRegistration } from '../../src/platform/notifyPolicy.ts';
import type {
  NoticeRegistration,
  NotifyPolicy,
  RegisteredNotification,
} from '../../src/platform/notifyPolicy.ts';
import type { NotificationData } from '../../src/sw/handlers.ts';
import { closeStaleRings } from '../../src/sw/shared.ts';

const shell = vi.hoisted(() => ({ active: false, notified: [] as [string, string | undefined][] }));
vi.mock('../../src/platform/desktop.ts', () => ({
  desktopActive: () => shell.active,
  desktopNotify: (tag: string, _title: string, _body: string, conversationId?: string) => {
    if (!shell.active) return false;
    shell.notified.push([tag, conversationId]);
    return true;
  },
}));

const CONVERSATION = '0193c3f0-0000-7000-8000-000000000001';
const made: string[] = [];
class FakeNotification {
  onclick: (() => void) | null = null;
  constructor(_title: string, options: { tag: string }) {
    made.push(options.tag);
  }
  close(): void {
    // nothing
  }
}

const on: NotifyPolicy = { allowed: () => true, content: () => 'full' };
const off: NotifyPolicy = { allowed: () => false, content: () => 'full' };
const notice = (ring: boolean, tag: string): Notice => ({
  title: 'Ayşe is calling',
  body: 'Incoming call',
  tag,
  silent: !ring,
  ring,
  onClick: () => undefined,
});

/**
 * The worker's registration as the browser keeps it: one notification per tag, a later one with
 * the same tag replaces the earlier (a push's as well as the page's).
 */
class FakeRegistration implements NoticeRegistration {
  readonly open = new Map<string, RegisteredNotification>();

  showNotification(_title: string, options?: NotificationOptions): Promise<void> {
    this.add(options?.tag ?? '', options?.data);
    return Promise.resolve();
  }

  /** What the worker shows for a push. */
  push(tag: string, kind: string): void {
    this.add(tag, { kind, callId: tag });
  }

  getNotifications(filter?: GetNotificationOptions): Promise<readonly RegisteredNotification[]> {
    return Promise.resolve(
      [...this.open.values()].filter((n) => filter?.tag === undefined || n.tag === filter.tag),
    );
  }

  kinds(): string[] {
    return [...this.open.values()].map(
      (n) => `${n.tag ?? ''}:${String((n.data as { kind?: string }).kind)}`,
    );
  }

  private add(tag: string, data: unknown): void {
    const shown: RegisteredNotification = {
      tag,
      data,
      close: () => {
        if (this.open.get(tag) === shown) this.open.delete(tag);
      },
    };
    this.open.set(tag, shown);
  }
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

afterEach(() => {
  registerNoticeRegistration(() => null);
  shell.active = false;
  shell.notified.length = 0;
  made.length = 0;
  vi.unstubAllGlobals();
});

describe('a call notification', () => {
  test('inside the desktop shell: no ring notification of the page; the missed call goes through the shell', () => {
    vi.stubGlobal('Notification', FakeNotification);
    shell.active = true;
    expect(showNotice(on, null, notice(true, 'ring'))).toBeNull();
    expect(
      showNotice(on, null, { ...notice(false, 'missed'), conversationId: CONVERSATION }),
    ).not.toBeNull();
    // A click on it opens this conversation (the shell knows nothing of `onClick`).
    expect(shell.notified).toEqual([['missed', CONVERSATION]]);
    expect(made).toEqual([]);
  });

  test("in a browser: the ring's notification is the browser's; the switch off shows nothing", () => {
    vi.stubGlobal('Notification', FakeNotification);
    expect(showNotice(on, null, notice(true, 'ring'))).not.toBeNull();
    expect(made).toEqual(['ring']);
    expect(showNotice(off, null, notice(true, 'again'))).toBeNull();
    expect(showNotice(off, null, notice(false, 'missed'))).toBeNull();
    expect(made).toEqual(['ring']);
  });

  test("with web push on: the ring's box and a push's for the same call are one; its end closes only the ring's", async () => {
    vi.stubGlobal('Notification', FakeNotification);
    const registration = new FakeRegistration();
    registerNoticeRegistration(() => registration);

    const ring = showNotice(on, null, notice(true, 'call-1'));
    expect(ring).not.toBeNull();
    expect(made).toEqual([]);
    expect(registration.kinds()).toEqual(['call-1:incoming_call']);
    // The push for the same call arrives: still one box.
    registration.push('call-1', 'incoming_call');
    expect(registration.kinds()).toEqual(['call-1:incoming_call']);
    // Another call rings meanwhile; the first ring ends: its box goes, the other call's stays.
    registration.push('call-2', 'incoming_call');
    ring?.close();
    await settle();
    expect(registration.kinds()).toEqual(['call-2:incoming_call']);

    // A push's missed call replaced the page's ring box before the ring's end was seen here: it stays.
    const late = showNotice(on, null, notice(true, 'call-3'));
    registration.push('call-3', 'missed_call');
    late?.close();
    await settle();
    expect(registration.kinds()).toEqual(['call-2:incoming_call', 'call-3:missed_call']);

    // The page's missed call goes through the registration too, and replaces the push's.
    const missed = showNotice(on, null, {
      ...notice(false, 'call-2'),
      conversationId: CONVERSATION,
    });
    expect(registration.open.get('call-2')?.data).toEqual({
      kind: 'missed_call',
      callId: 'call-2',
      conversationId: CONVERSATION,
    });
    missed?.close();
    await settle();
    expect(registration.kinds()).toEqual(['call-3:missed_call']);
    expect(made).toEqual([]);
  });

  test("a ring's box outlives its tab: the next page whose push turns on closes it, a push's stays", async () => {
    vi.stubGlobal('Notification', FakeNotification);
    const registration = new FakeRegistration();
    registerNoticeRegistration(() => registration);
    const before = Date.now();
    showNotice(on, null, { ...notice(true, 'call-1'), ringEndsAt: before + 30_000 });
    const data = registration.open.get('call-1')?.data as NotificationData;
    expect(data).toMatchObject({ kind: 'incoming_call', ringEndsAt: before + 30_000 });
    expect(data.shownAt).toBeGreaterThanOrEqual(before);
    // The tab went away during the ring; a push rings another call.
    registration.push('call-2', 'incoming_call');
    // A later page's push turns on (`usePush.ts`): the earlier page's ring box goes.
    closeStaleRings(await registration.getNotifications(), before + 1, Date.now() + 1);
    expect(registration.kinds()).toEqual(['call-2:incoming_call']);
  });

  test('with web push on, inside the desktop shell: as without it (no ring box; the missed call through the shell)', () => {
    vi.stubGlobal('Notification', FakeNotification);
    const registration = new FakeRegistration();
    registerNoticeRegistration(() => registration);
    shell.active = true;
    expect(showNotice(on, null, notice(true, 'ring'))).toBeNull();
    expect(showNotice(on, null, notice(false, 'missed'))).not.toBeNull();
    expect(shell.notified).toEqual([['missed', undefined]]);
    expect(registration.kinds()).toEqual([]);
    expect(made).toEqual([]);
  });
});
