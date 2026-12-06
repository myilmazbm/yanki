// The desktop module (src/platform/desktop.ts and its lazy desktopBridge.ts): nothing happens in a browser; inside the shell it waits for the
// shell's grant, then sends notifications, the counter and external links over the bridge, and opens only the
// application paths the shell names.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as DesktopModule from '../src/platform/desktop.ts';

type Desktop = typeof DesktopModule;

interface Call {
  cmd: string;
  args: Record<string, unknown> | undefined;
}

function fakeShell(granted: () => boolean) {
  const calls: Call[] = [];
  // One listener per event the page listens to (`desktop://open`, `desktop://update`).
  const callbacks = new Map<number, (event: { payload?: unknown }) => void>();
  const events = new Map<string, number>();
  const internals = {
    invoke(cmd: string, args?: Record<string, unknown>): Promise<unknown> {
      calls.push({ cmd, args });
      if (cmd === 'plugin:event|listen' && args !== undefined)
        events.set(args.event as string, args.handler as number);
      if (!granted()) return Promise.reject(new Error(`Command ${cmd} not allowed by ACL`));
      return Promise.resolve(cmd === 'desktop_hello' ? { version: 1 } : null);
    },
    transformCallback(callback: (event: { payload?: unknown }) => void): number {
      callbacks.set(callbacks.size + 1, callback);
      return callbacks.size;
    },
  };
  const emit = (payload: unknown) => {
    const id = events.get('desktop://open');
    if (id !== undefined) callbacks.get(id)?.({ payload });
  };
  return { internals, calls, emit };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('desktop bridge module', () => {
  let desktop: Desktop;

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
});
