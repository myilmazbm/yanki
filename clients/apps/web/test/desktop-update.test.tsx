// The desktop update note (src/platform/update): inside the shell it shows the shell's update state as a quiet status
// (never a dialog, never the focus), follows the shell's event, keeps "updated" until it is closed, and is never
// fetched while there is nothing to show.
import { act, screen } from '@testing-library/react';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';

type Listener = (event: { payload?: unknown }) => void;

function fakeShell(status: unknown) {
  const listeners = new Map<number, Listener>();
  const listened = new Map<string, number>();
  let next = 1;
  const internals = {
    invoke(cmd: string, args?: Record<string, unknown>): Promise<unknown> {
      if (cmd === 'desktop_hello') return Promise.resolve({ version: 1 });
      if (cmd === 'desktop_update_status') return Promise.resolve(status);
      if (cmd === 'plugin:event|listen' && args !== undefined)
        listened.set(args.event as string, args.handler as number);
      return Promise.resolve(null);
    },
    transformCallback(callback: Listener): number {
      listeners.set(next, callback);
      return next++;
    },
  };
  const emit = (event: string, payload: unknown) => {
    const id = listened.get(event);
    if (id !== undefined) listeners.get(id)?.({ payload });
  };
  return { internals, emit };
}

describe('desktop update note', () => {
  beforeAll(async () => {
    // The bridge and the note are lazy parts, imported again after each `vi.resetModules()`: their
    // first transform (with the React Compiler) under a loaded suite took longer than the test's
    // time. Transformed here first, so the waits below are for the shell's state, not the transform.
    await import('../src/platform/desktopBridge.ts');
    await import('../src/platform/update/DesktopUpdate.tsx');
  });

  afterEach(() => {
    delete (window as unknown as { __TAURI_INTERNALS__?: unknown }).__TAURI_INTERNALS__;
    document.querySelector('[data-desktop-update]')?.remove();
  });

  it("shows the shell's state quietly and follows it", async () => {
    vi.resetModules();
    const shell = fakeShell({ state: 'available', currentVersion: '1.0.0', version: '1.2.0' });
    (window as unknown as { __TAURI_INTERNALS__: unknown }).__TAURI_INTERNALS__ = shell.internals;
    const before = document.activeElement;
    const desktop = await import('../src/platform/desktop.ts');
    desktop.startDesktop(() => undefined);

    // IT's copy: a new version exists, this computer's copy is updated by IT.
    const note = await screen.findByRole('status', {}, { timeout: 10_000 });
    expect(note.textContent).toContain('1.2.0');
    expect(note.textContent).toMatch(/BT biriminiz|IT department/);
    expect(document.activeElement).toBe(before);
    expect(screen.queryByRole('dialog')).toBeNull();

    await act(async () => {
      shell.emit('desktop://update', {
        state: 'downloading',
        currentVersion: '1.0.0',
        version: '1.3.0',
      });
      await new Promise((r) => setTimeout(r, 0));
    });
    expect((await screen.findByRole('status')).textContent).toContain('1.3.0');
    // While the update is under way the note cannot be closed.
    expect(screen.queryByRole('button')).toBeNull();

    // After the restart: "updated" stays through the shell's next look until the user closes it.
    await act(async () => {
      shell.emit('desktop://update', {
        state: 'updated',
        currentVersion: '1.3.0',
        version: '1.3.0',
      });
      await new Promise((r) => setTimeout(r, 0));
    });
    await act(async () => {
      shell.emit('desktop://update', { state: 'checking', currentVersion: '1.3.0' });
      await new Promise((r) => setTimeout(r, 0));
    });
    expect(screen.getByRole('status').textContent).toContain('1.3.0');
    await act(async () => {
      screen.getByRole('button').click();
      await new Promise((r) => setTimeout(r, 0));
    });
    expect(screen.queryByRole('status')).toBeNull();

    // An installation that did not happen: said once, with the shell's tray menu item (its name as the shell's
    // i18n.rs gives it) and whom to contact, and it can be closed.
    await act(async () => {
      shell.emit('desktop://update', {
        state: 'failed',
        currentVersion: '1.3.0',
        version: '1.4.0',
      });
      await new Promise((r) => setTimeout(r, 0));
    });
    const failed = await screen.findByRole('status');
    expect(failed.textContent).toContain('1.4.0');
    expect(failed.textContent).toMatch(/BT biriminize|IT department/);
    expect(failed.textContent).toMatch(/Güncellemeyi yeniden dene|Try the update again/);
    expect(screen.getByRole('button')).toBeTruthy();
  });

  it('loads nothing while there is nothing to show', async () => {
    vi.resetModules();
    const shell = fakeShell({ state: 'idle', currentVersion: '1.0.0' });
    (window as unknown as { __TAURI_INTERNALS__: unknown }).__TAURI_INTERNALS__ = shell.internals;
    const desktop = await import('../src/platform/desktop.ts');
    desktop.startDesktop(() => undefined);
    await vi.waitFor(() => {
      expect(desktop.desktopActive()).toBe(true);
    });
    await new Promise((r) => setTimeout(r, 20));
    expect(document.querySelector('[data-desktop-update]')).toBeNull();
  });
});
