// A call's notifications through the application's path (features/calls/ring/notices.ts): inside
// the desktop shell a ring raises none of the page's own (the shell's message notification could
// not be withdrawn when the ring ends and plays Windows' sound; the shell's incoming-call
// notification is the notification), while the missed call still goes through the shell; in a
// browser a ring's notification is shown as before; the person's switch rules both.
import { afterEach, describe, expect, test, vi } from 'vitest';
import { showNotice } from '../../src/features/calls/ring/notices.ts';
import type { Notice } from '../../src/features/calls/ring/notices.ts';
import type { NotifyPolicy } from '../../src/platform/notifyPolicy.ts';

const shell = vi.hoisted(() => ({ active: false, notified: [] as string[] }));
vi.mock('../../src/platform/desktop.ts', () => ({
  desktopActive: () => shell.active,
  desktopNotify: (tag: string) => {
    if (!shell.active) return false;
    shell.notified.push(tag);
    return true;
  },
}));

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

afterEach(() => {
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
    expect(showNotice(on, null, notice(false, 'missed'))).not.toBeNull();
    expect(shell.notified).toEqual(['missed']);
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
});
