// The desktop module (src/platform/desktop.ts and its lazy desktopBridge.ts): nothing happens in a browser; inside the shell it waits for the
// shell's grant, then sends notifications, the counter and external links over the bridge, and opens only the
// application paths the shell names.
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as DesktopModule from '../src/platform/desktop.ts';

type Desktop = typeof DesktopModule;

interface Call {
  cmd: string;
  args: Record<string, unknown> | undefined;
}

/** The shell's word on the window, numbered (presence.rs). */
interface Word {
  active: boolean;
  seq: number;
}

/** `presence`: what the shell says about the window (`undefined`: a shell from before it said anything). */
function fakeShell(granted: () => boolean, presence: () => Word | undefined = () => undefined) {
  const calls: Call[] = [];
  // One listener per event the page listens to (`desktop://open`, `desktop://update`, `desktop://presence`).
  const callbacks = new Map<number, (event: { payload?: unknown }) => void>();
  const events = new Map<string, number>();
  const internals = {
    invoke(cmd: string, args?: Record<string, unknown>): Promise<unknown> {
      calls.push({ cmd, args });
      if (cmd === 'plugin:event|listen' && args !== undefined)
        events.set(args.event as string, args.handler as number);
      if (!granted()) return Promise.reject(new Error(`Command ${cmd} not allowed by ACL`));
      if (cmd === 'desktop_hello') return Promise.resolve({ version: 1, ...presence() });
      if (cmd === 'desktop_set_pending') return Promise.resolve({ ...presence() });
      return Promise.resolve(null);
    },
    transformCallback(callback: (event: { payload?: unknown }) => void): number {
      callbacks.set(callbacks.size + 1, callback);
      return callbacks.size;
    },
  };
  const emit = (payload: unknown, event = 'desktop://open') => {
    const id = events.get(event);
    if (id !== undefined) callbacks.get(id)?.({ payload });
  };
  return { internals, calls, emit };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('desktop bridge module', () => {
  let desktop: Desktop;

  beforeAll(async () => {
    // The bridge is a lazy chunk, imported again after each `vi.resetModules()`: transformed here
    // first, so the waits below are for the shell's answers, not the first transform.
    await import('../src/platform/desktopBridge.ts');
  });

  beforeEach(async () => {
    vi.resetModules();
    desktop = await import('../src/platform/desktop.ts');
  });

  afterEach(() => {
    delete (window as unknown as { __TAURI_INTERNALS__?: unknown }).__TAURI_INTERNALS__;
  });

  it('does nothing in a browser', () => {
    const open = vi.fn();
    desktop.startDesktop(open);
    desktop.desktopSetUnread(3);
    expect(desktop.desktopActive()).toBe(false);
    expect(desktop.desktopNotify('t', 'title', 'body')).toBe(false);
  });

  it('waits for the grant, then uses the bridge', async () => {
    let granted = false;
    const shell = fakeShell(() => granted);
    (window as unknown as { __TAURI_INTERNALS__: unknown }).__TAURI_INTERNALS__ = shell.internals;
    const open = vi.fn();
    const ready = vi.fn();
    addEventListener(desktop.DESKTOP_EVENT, ready);

    desktop.startDesktop(open);
    desktop.desktopSetUnread(5);
    // The bridge's own chunk loads, says hello and is refused: not granted yet.
    await vi.waitFor(() => {
      expect(shell.calls.some((c) => c.cmd === 'desktop_hello')).toBe(true);
    });
    await flush();
    expect(desktop.desktopActive()).toBe(false);
    expect(desktop.desktopNotify('t', 'title', 'body')).toBe(false);

    granted = true;
    dispatchEvent(new Event('yanki-desktop-ready'));
    await flush();
    expect(desktop.desktopActive()).toBe(true);
    expect(ready).toHaveBeenCalledTimes(1);
    // The counter the page had before the grant is sent once the bridge is there.
    expect(shell.calls).toContainEqual({ cmd: 'desktop_set_unread', args: { count: 5 } });

    const id = '0193a5b2-7c4d-7e8f-9a0b-1c2d3e4f5a6b';
    expect(desktop.desktopNotify(id, 'title', 'body', id)).toBe(true);
    expect(shell.calls).toContainEqual({
      cmd: 'desktop_notify',
      args: { notice: { tag: id, title: 'title', body: 'body', conversationId: id } },
    });

    shell.emit({ path: `/chat/${id}?seq=4` });
    shell.emit({ path: 'https://evil.example/' });
    shell.emit({ path: '/api/v1/ping' });
    expect(open.mock.calls).toEqual([[`/chat/${id}?seq=4`]]);

    const link = document.createElement('a');
    link.href = 'https://example.org/page';
    link.target = '_blank';
    document.body.append(link);
    const click = new MouseEvent('click', { bubbles: true, cancelable: true, button: 0 });
    link.dispatchEvent(click);
    link.remove();
    expect(click.defaultPrevented).toBe(true);
    expect(shell.calls).toContainEqual({
      cmd: 'desktop_open_external',
      args: { url: 'https://example.org/page' },
    });
    removeEventListener(desktop.DESKTOP_EVENT, ready);
  });

  it("follows the shell's word on the window and reports the page's work in hand", async () => {
    const shellSays: Word = { active: false, seq: 1 };
    const shell = fakeShell(
      () => true,
      () => ({ ...shellSays }),
    );
    (window as unknown as { __TAURI_INTERNALS__: unknown }).__TAURI_INTERNALS__ = shell.internals;
    let pending = true;
    desktop.setDesktopPending(() => pending);
    const changes = vi.fn();
    addEventListener(desktop.DESKTOP_PRESENCE_EVENT, changes);
    // No word before the bridge answered: the caller keeps the browser's rule.
    expect(desktop.desktopPresence()).toBeUndefined();

    desktop.startDesktop(vi.fn());
    await vi.waitFor(() => {
      expect(desktop.desktopActive()).toBe(true);
    });
    await flush();
    // The hello's word ("not active"), and the work in hand reported once the listener is in place.
    expect(desktop.desktopPresence()).toBe(false);
    expect(shell.calls).toContainEqual({ cmd: 'desktop_set_pending', args: { pending: true } });

    // Every change the shell sends; the page is told through its event.
    shell.emit({ active: true, seq: 2 }, 'desktop://presence');
    expect(desktop.desktopPresence()).toBe(true);
    shell.emit({ active: 'yes', seq: 3 }, 'desktop://presence');
    expect(desktop.desktopPresence()).toBe(true);
    shell.emit({ active: false, seq: 3 }, 'desktop://presence');
    expect(desktop.desktopPresence()).toBe(false);
    expect(changes).toHaveBeenCalledTimes(3);
    // A word older than the last one applied (an answer computed before a change, arriving after its event): ignored.
    shell.emit({ active: true, seq: 2 }, 'desktop://presence');
    expect(desktop.desktopPresence()).toBe(false);
    shellSays.active = true;
    shellSays.seq = 1;

    // The work ends: said once, at the next look (a hidden page is looked at on its way out too).
    pending = false;
    document.dispatchEvent(new Event('visibilitychange'));
    await flush();
    const reports = shell.calls.filter((c) => c.cmd === 'desktop_set_pending');
    expect(reports.at(-1)?.args).toEqual({ pending: false });
    // Its answer carried the stale word (seq 1): the page stays with the newer one.
    expect(desktop.desktopPresence()).toBe(false);
    document.dispatchEvent(new Event('visibilitychange'));
    expect(shell.calls.filter((c) => c.cmd === 'desktop_set_pending')).toHaveLength(reports.length);
    removeEventListener(desktop.DESKTOP_PRESENCE_EVENT, changes);
  });
});
