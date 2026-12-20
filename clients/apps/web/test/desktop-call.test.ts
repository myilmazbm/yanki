// A call and the desktop shell (src/platform/desktopCall.ts, bridge version 2): in a browser every function says "the
// page rings" and throws nothing; an M4 shell (version 1) gets only the "work in hand" for a call; a shell of version 2
// decides who rings, tells the page what the person pressed and hears the call this device is in.
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import type * as DesktopModule from '../src/platform/desktop.ts';
import type * as CallModule from '../src/platform/desktopCall.ts';

interface Call {
  cmd: string;
  args: Record<string, unknown> | undefined;
}

function fakeShell(version: number, ring: unknown = { owner: 'shell', reason: 'raised' }) {
  const calls: Call[] = [];
  const callbacks = new Map<number, (event: { payload?: unknown }) => void>();
  const events = new Map<string, number>();
  const internals = {
    invoke(cmd: string, args?: Record<string, unknown>): Promise<unknown> {
      calls.push({ cmd, args });
      if (cmd === 'plugin:event|listen' && args !== undefined)
        events.set(args.event as string, args.handler as number);
      if (cmd === 'desktop_hello')
        return Promise.resolve({ version, active: false, seq: 1, screenShare: true });
      // An M4 shell has no such command: its ACL refuses it.
      if (cmd.startsWith('desktop_ring') || cmd === 'desktop_set_in_call')
        return version >= 2
          ? Promise.resolve(cmd === 'desktop_ring' ? ring : null)
          : Promise.reject(new Error('not allowed'));
      return Promise.resolve(null);
    },
    transformCallback(callback: (event: { payload?: unknown }) => void): number {
      callbacks.set(callbacks.size + 1, callback);
      return callbacks.size;
    },
  };
  const emit = (event: string, payload: unknown) => {
    const id = events.get(event);
    if (id !== undefined) callbacks.get(id)?.({ payload });
  };
  return { internals, calls, emit };
}

const REQUEST = {
  callId: '0193a5b2-7c4d-7e8f-9a0b-1c2d3e4f5a6b',
  title: 'Ayşe',
  body: 'Sesli arama',
  answer: 'Yanıtla',
  decline: 'Reddet',
  video: false,
  remainingMs: 45_000,
};

describe('desktop call module', () => {
  let desktop: typeof DesktopModule;
  let call: typeof CallModule;

  beforeAll(async () => {
    // The bridge is a lazy chunk, imported again after each `vi.resetModules()`: transformed here
    // first, so the waits below are for the shell's answers, not the first transform.
    await import('../src/platform/desktopBridge.ts');
  });

  beforeEach(async () => {
    vi.resetModules();
    desktop = await import('../src/platform/desktop.ts');
    call = await import('../src/platform/desktopCall.ts');
  });

  afterEach(() => {
    delete (window as unknown as { __TAURI_INTERNALS__?: unknown }).__TAURI_INTERNALS__;
  });

  async function inShell(version: number, ring?: unknown) {
    const shell = fakeShell(version, ring);
    (window as unknown as { __TAURI_INTERNALS__: unknown }).__TAURI_INTERNALS__ = shell.internals;
    desktop.startDesktop(vi.fn());
    await vi.waitFor(() => {
      expect(desktop.desktopActive()).toBe(true);
    });
    return shell;
  }

  it('says "the page rings" in a browser and throws nothing', async () => {
    expect(call.desktopShell()).toBeNull();
    await expect(call.desktopRing(REQUEST)).resolves.toEqual({ owner: 'page', reason: 'no-shell' });
    expect(() => {
      call.desktopRingEnd(REQUEST.callId, 'cancelled');
      call.desktopSetInCall(REQUEST.callId);
      call.onDesktopCall(vi.fn())();
    }).not.toThrow();
  });

  it('gives an M4 shell only the work in hand of a call', async () => {
    const shell = await inShell(1);
    expect(call.desktopShell()).toEqual({ version: 1, ring: false, screenShare: false });
    await expect(call.desktopRing(REQUEST)).resolves.toEqual({
      owner: 'page',
      reason: 'version-1',
    });
    call.desktopSetInCall(REQUEST.callId);
    await vi.waitFor(() => {
      expect(shell.calls).toContainEqual({ cmd: 'desktop_set_pending', args: { pending: true } });
    });
    expect(
      shell.calls.some((c) => c.cmd.startsWith('desktop_ring') || c.cmd === 'desktop_set_in_call'),
    ).toBe(false);
  });

  it('lets a shell of version 2 decide who rings and tells the page what was pressed', async () => {
    const shell = await inShell(2);
    expect(call.desktopShell()).toEqual({ version: 2, ring: true, screenShare: true });
    const heard = vi.fn();
    call.onDesktopCall(heard);
    await expect(call.desktopRing(REQUEST)).resolves.toEqual({ owner: 'shell', reason: 'raised' });
    expect(shell.calls).toContainEqual({ cmd: 'desktop_ring', args: { ring: REQUEST } });
    // The listener was in place before the ring was asked for.
    const listen = shell.calls.findIndex(
      (c) => c.cmd === 'plugin:event|listen' && c.args?.event === 'desktop://call',
    );
    expect(listen).toBeGreaterThanOrEqual(0);
    expect(listen).toBeLessThan(shell.calls.findIndex((c) => c.cmd === 'desktop_ring'));

    shell.emit('desktop://call', { callId: REQUEST.callId, action: 'decline' });
    shell.emit('desktop://call', {
      callId: REQUEST.callId,
      action: 'dismissed',
      reason: 'timeout',
    });
    shell.emit('desktop://call', { callId: REQUEST.callId, action: 'explode' });
    expect(heard.mock.calls).toEqual([
      [{ callId: REQUEST.callId, action: 'decline' }],
      [{ callId: REQUEST.callId, action: 'dismissed', reason: 'timeout' }],
    ]);

    call.desktopRingEnd(REQUEST.callId, 'answered-elsewhere');
    call.desktopSetInCall(REQUEST.callId);
    await vi.waitFor(() => {
      expect(shell.calls).toContainEqual({ cmd: 'desktop_set_pending', args: { pending: true } });
    });
    expect(shell.calls).toContainEqual({
      cmd: 'desktop_ring_end',
      args: { callId: REQUEST.callId, reason: 'answered-elsewhere' },
    });
    expect(shell.calls).toContainEqual({
      cmd: 'desktop_set_in_call',
      args: { callId: REQUEST.callId },
    });
  });

  it('waits inside the shell for a late hello, then rings, ends and reports the call in order', async () => {
    const shell = fakeShell(2);
    let granted = false;
    const invoke = shell.internals.invoke.bind(shell.internals);
    // The shell grants the bridge only after the page loaded: until then the hello is refused.
    shell.internals.invoke = (cmd: string, args?: Record<string, unknown>) =>
      cmd === 'desktop_hello' && !granted
        ? Promise.reject(new Error('not allowed'))
        : invoke(cmd, args);
    (window as unknown as { __TAURI_INTERNALS__: unknown }).__TAURI_INTERNALS__ = shell.internals;
    desktop.startDesktop(vi.fn());
    call.desktopSetInCall(REQUEST.callId);
    const ringing = call.desktopRing(REQUEST);
    call.desktopRingEnd(REQUEST.callId, 'cancelled');
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(shell.calls.some((c) => c.cmd.startsWith('desktop_'))).toBe(false);

    granted = true;
    dispatchEvent(new Event('yanki-desktop-ready'));
    await expect(ringing).resolves.toEqual({ owner: 'shell', reason: 'raised' });
    await vi.waitFor(() => {
      expect(shell.calls).toContainEqual({
        cmd: 'desktop_ring_end',
        args: { callId: REQUEST.callId, reason: 'cancelled' },
      });
      expect(shell.calls).toContainEqual({
        cmd: 'desktop_set_in_call',
        args: { callId: REQUEST.callId },
      });
      expect(shell.calls).toContainEqual({ cmd: 'desktop_set_pending', args: { pending: true } });
    });
    const at = (cmd: string) => shell.calls.findIndex((c) => c.cmd === cmd);
    expect(at('desktop_ring')).toBeLessThan(at('desktop_ring_end'));
  });

  it('falls back to the page when the shell answers nothing usable', async () => {
    await inShell(2, null);
    await expect(call.desktopRing(REQUEST)).resolves.toEqual({ owner: 'page', reason: 'error' });
  });
});
