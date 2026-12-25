// The call kit's rules a regression would hide (src/ui/call): the incoming-call box never takes
// the focus, is announced once and is reached and left by the keyboard without losing what was
// typed; the call bar's toggles expose their state; the grid pages and reports what it shows,
// also after a resize; and every class of the folder carries the kit's prefix (an unprefixed one
// builds no CSS: the element would quietly lose its style).
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { setLocalePreference } from '@yanki/i18n/web';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { useState } from 'react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { mountAnnouncer } from '../../src/ui/announcer.ts';
import { CallAction, CallToggle } from '../../src/ui/call/CallControls.tsx';
import { DeviceSelect } from '../../src/ui/call/DeviceSelect.tsx';
import { IncomingCallBox, IncomingCallStack } from '../../src/ui/call/IncomingCall.tsx';
import { TileGrid } from '../../src/ui/call/TileGrid.tsx';
import { VideoTile } from '../../src/ui/call/VideoTile.tsx';
import { Menu, MenuItem, UiProvider } from '../../src/ui/index.ts';

beforeEach(() => {
  setLocalePreference('tr');
  mountAnnouncer();
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

function assertive(): HTMLElement {
  const region = document.querySelector<HTMLElement>('[data-announcer="assertive"]');
  if (region === null) throw new Error('no assertive region');
  return region;
}

function Ringing({ remaining, ringing }: { remaining: number; ringing: boolean }) {
  return (
    <UiProvider>
      <textarea aria-label="Mesaj" defaultValue="yarım kalan cümle" />
      {ringing ? (
        <IncomingCallStack>
          <IncomingCallBox
            callerName="Ayşe Yılmaz"
            media="audio"
            remainingSeconds={remaining}
            onAnswer={() => undefined}
            onDecline={() => undefined}
          />
        </IncomingCallStack>
      ) : null}
    </UiProvider>
  );
}

test('the incoming-call box keeps the focus where it is, is announced once and is reached and left by keyboard', () => {
  vi.useFakeTimers();
  const { rerender } = render(<Ringing remaining={30} ringing={false} />);
  const field = screen.getByRole('textbox', { name: 'Mesaj' });
  field.focus();

  rerender(<Ringing remaining={30} ringing />);
  expect(document.activeElement).toBe(field);
  act(() => {
    vi.advanceTimersByTime(50);
  });
  expect(assertive().textContent).toBe(
    'Ayşe Yılmaz sesli arıyor. Yanıtlamak için Ctrl+Shift+Boşluk.',
  );
  const box = screen.getByRole('dialog', { name: 'Ayşe Yılmaz' });
  expect(screen.getByRole('region', { name: 'Gelen aramalar' }).contains(box)).toBe(true);

  // The remaining time ticks: nothing is announced again.
  assertive().textContent = '';
  rerender(<Ringing remaining={29} ringing />);
  act(() => {
    vi.advanceTimersByTime(100);
  });
  expect(assertive().textContent).toBe('');

  // The key moves the focus to Answer; Escape puts it back, the text untouched.
  fireEvent.keyDown(field, { key: ' ', code: 'Space', ctrlKey: true, shiftKey: true });
  expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Yanıtla' }));
  fireEvent.keyDown(screen.getByRole('button', { name: 'Yanıtla' }), { key: 'Escape' });
  expect(document.activeElement).toBe(field);
  expect((field as HTMLTextAreaElement).value).toBe('yarım kalan cümle');

  // The box goes away (declined, answered elsewhere) with the focus in it: back to the field.
  fireEvent.keyDown(field, { key: ' ', code: 'Space', ctrlKey: true, shiftKey: true });
  expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Yanıtla' }));
  rerender(<Ringing remaining={20} ringing={false} />);
  expect(document.activeElement).toBe(field);
});

test('a toggle exposes on, busy and disabled, and ignores presses while busy or disabled', () => {
  const onToggle = vi.fn();
  const { rerender } = render(
    <UiProvider>
      <CallToggle kind="microphone" on onToggle={onToggle} />
    </UiProvider>,
  );
  const button = screen.getByRole('button', { name: 'Mikrofon' });
  expect(button.getAttribute('aria-pressed')).toBe('true');
  fireEvent.click(button);
  expect(onToggle).toHaveBeenCalledTimes(1);

  rerender(
    <UiProvider>
      <CallToggle kind="microphone" on={false} busy onToggle={onToggle} />
    </UiProvider>,
  );
  expect(button.getAttribute('aria-pressed')).toBe('false');
  expect(button.getAttribute('aria-disabled')).toBe('true');
  expect(button.hasAttribute('disabled')).toBe(false);
  expect(screen.getByRole('button', { description: 'Açılıyor' })).toBe(button);
  fireEvent.click(button);

  rerender(
    <UiProvider>
      <CallToggle
        kind="microphone"
        on={false}
        onToggle={onToggle}
        disabledReason="İzleyiciler yayın yapamaz."
      />
    </UiProvider>,
  );
  expect(screen.getByRole('button', { description: 'İzleyiciler yayın yapamaz.' })).toBe(button);
  fireEvent.click(button);
  expect(onToggle).toHaveBeenCalledTimes(1);
});

test('a disabled "more" button does not open its menu, by pointer or by key', async () => {
  const user = userEvent.setup();
  const more = (disabledReason?: string) => (
    <UiProvider>
      <Menu
        trigger={
          <CallAction kind="more" {...(disabledReason === undefined ? {} : { disabledReason })} />
        }
      >
        <MenuItem onSelect={() => undefined}>Kayıt</MenuItem>
      </Menu>
    </UiProvider>
  );
  const { rerender } = render(more('Arama bitiyor.'));
  const button = screen.getByRole('button', { name: 'Diğer işlemler' });
  await user.click(button);
  expect(screen.queryByRole('menuitem')).toBeNull();
  button.focus();
  for (const key of ['{Enter}', '{ArrowDown}', ' ']) {
    await user.keyboard(key);
    expect(screen.queryByRole('menuitem')).toBeNull();
  }

  rerender(more());
  await user.click(button);
  expect(screen.getByRole('menuitem', { name: 'Kayıt' })).toBeDefined();
});

test('a device state that appears later is announced, or takes the focus the field had', () => {
  vi.useFakeTimers();
  const microphones = [{ id: 'm1', label: 'Mikrofon dizisi' }];
  const select = (devices: typeof microphones, blocked: boolean) => (
    <UiProvider>
      <DeviceSelect
        kind="microphone"
        devices={devices}
        value="m1"
        onValueChange={() => undefined}
        blocked={blocked}
      />
    </UiProvider>
  );
  const { rerender } = render(select(microphones, false));
  const polite = () => document.querySelector('[data-announcer="polite"]')?.textContent;

  // The focus on the select: the refusal that replaces it takes the focus (and is read there).
  screen.getByRole('combobox', { name: 'Mikrofon' }).focus();
  rerender(select(microphones, true));
  expect(document.activeElement?.textContent).toBe('Mikrofon izni verilmedi.');

  // The focus elsewhere: the state is announced, once.
  rerender(select(microphones, false));
  act(() => {
    (document.activeElement as HTMLElement | null)?.blur();
  });
  rerender(select([], false));
  act(() => {
    vi.advanceTimersByTime(50);
  });
  expect(polite()).toBe('Mikrofon bulunamadı.');
  expect(document.activeElement).toBe(document.body);
});

/** A ResizeObserver the test drives: `resize` sets the grid box's size and reports it. */
function stubResizeObserver() {
  const callbacks: (() => void)[] = [];
  vi.stubGlobal(
    'ResizeObserver',
    class {
      constructor(callback: () => void) {
        callbacks.push(callback);
      }
      observe(): void {
        // The test calls the callbacks itself.
      }
      disconnect(): void {
        // Nothing to stop.
      }
    },
  );
  return (element: HTMLElement, width: number, height: number) => {
    Object.defineProperty(element, 'clientWidth', { configurable: true, value: width });
    Object.defineProperty(element, 'clientHeight', { configurable: true, value: height });
    act(() => {
      for (const callback of callbacks) callback();
    });
  };
}

test('the grid pages, says the page, and reports what is on screen after paging and resizing', () => {
  vi.useFakeTimers();
  document.documentElement.style.fontSize = '16px';
  const resize = stubResizeObserver();
  const reports: string[][] = [];
  const keys = Array.from({ length: 20 }, (_, index) => `p${String(index)}`);
  function Grid() {
    const [shown, setShown] = useState<readonly string[]>([]);
    return (
      <UiProvider>
        <TileGrid
          keys={keys}
          maxTiles={16}
          onVisibleChange={(visible) => {
            reports.push([...visible]);
            setShown(visible);
          }}
          renderTile={(key) => <span>{key}</span>}
        />
        <output>{shown.length}</output>
      </UiProvider>
    );
  }
  render(<Grid />);
  const region = screen.getByRole('region', { name: 'Katılımcılar' });
  const list = region.querySelector('ul');
  if (list === null) throw new Error('no tile list');
  // A box of no size (jsdom lays nothing out): the limit holds.
  expect(reports).toEqual([keys.slice(0, 16)]);
  expect(screen.getByText('Sayfa 1 / 2')).toBeDefined();

  fireEvent.click(screen.getByRole('button', { name: 'Sonraki sayfa' }));
  expect(reports.at(-1)).toEqual(keys.slice(16));
  expect(screen.getAllByRole('listitem').map((item) => item.textContent)).toEqual(keys.slice(16));
  act(() => {
    vi.advanceTimersByTime(50);
  });
  expect(document.querySelector('[data-announcer="polite"]')?.textContent).toBe('Sayfa 2 / 2');
  // Next on the last page keeps its focus and does nothing.
  const next = screen.getByRole('button', { name: 'Sonraki sayfa' });
  expect(next.getAttribute('aria-disabled')).toBe('true');

  // A box too small for sixteen readable tiles (10 rem wide each): four a page, the page kept
  // within range, and the report follows.
  resize(list, 400, 225);
  expect(screen.getByText('Sayfa 2 / 5')).toBeDefined();
  expect(reports.at(-1)).toEqual(keys.slice(4, 8));
  expect(screen.getAllByRole('listitem').map((item) => item.textContent)).toEqual(keys.slice(4, 8));
  // The same set is not reported twice.
  const count = reports.length;
  resize(list, 401, 225);
  expect(reports.length).toBe(count);
});

test('a grid that is measured at once reports only the set that fits, not the limit first', () => {
  document.documentElement.style.fontSize = '16px';
  stubResizeObserver();
  // Every list has a box of 400 by 225 from the start: four readable tiles, not sixteen.
  vi.spyOn(Element.prototype, 'clientWidth', 'get').mockReturnValue(400);
  vi.spyOn(Element.prototype, 'clientHeight', 'get').mockReturnValue(225);
  const reports: string[][] = [];
  const keys = Array.from({ length: 20 }, (_, index) => `p${String(index)}`);
  render(
    <UiProvider>
      <TileGrid
        keys={keys}
        maxTiles={16}
        onVisibleChange={(visible) => {
          reports.push([...visible]);
        }}
        renderTile={(key) => <span>{key}</span>}
      />
    </UiProvider>,
  );
  expect(reports).toEqual([keys.slice(0, 4)]);
});

test('the focus on the pager goes to the grid when one page is left', () => {
  const keys = Array.from({ length: 20 }, (_, index) => `p${String(index)}`);
  const grid = (count: number) => (
    <UiProvider>
      <TileGrid
        keys={keys.slice(0, count)}
        maxTiles={16}
        onVisibleChange={() => undefined}
        renderTile={(key) => <span>{key}</span>}
      />
    </UiProvider>
  );
  const { rerender } = render(grid(20));
  screen.getByRole('button', { name: 'Sonraki sayfa' }).focus();
  rerender(grid(10));
  expect(screen.queryByRole('button', { name: 'Sonraki sayfa' })).toBeNull();
  expect(document.activeElement).toBe(screen.getByRole('region', { name: 'Katılımcılar' }));
});

test('every class in the call kit carries its prefix', () => {
  const folder = join(import.meta.dirname, '../../src/ui/call');
  const problems: string[] = [];
  for (const file of readdirSync(folder).filter((name) => name.endsWith('.tsx'))) {
    const code = readFileSync(join(folder, file), 'utf8');
    // className="…" and every quoted string that holds at least one prefixed class.
    const lists = [
      ...[...code.matchAll(/className="([^"]*)"/g)].map((match) => match[1] ?? ''),
      ...[...code.matchAll(/'([^'\n]*\byc:[^'\n]*)'/g)].map((match) => match[1] ?? ''),
    ];
    for (const list of lists)
      for (const name of list.split(/\s+/).filter(Boolean))
        if (!name.startsWith('yc:')) problems.push(`${file}: ${name}`);
  }
  expect(problems).toEqual([]);
});

test('a lost connection is written on the tile and read once; no other state writes it', () => {
  const { container, rerender } = render(
    <VideoTile name="Ayşe Yılmaz" videoOn={false} muted quality="lost" />,
  );
  const drawn = (): string | undefined => container.querySelector('[data-lost-mark]')?.textContent;
  /** What a screen reader gets of the tile: the text outside its hidden parts. */
  const read = (): string => {
    const copy = container.cloneNode(true) as HTMLElement;
    for (const hidden of copy.querySelectorAll('[aria-hidden]')) hidden.remove();
    return copy.textContent;
  };
  expect(drawn()).toBe('bağlantı koptu');
  expect(read()).toBe('mikrofonu kapalı, bağlantı koptu');
  for (const quality of ['good', 'poor'] as const) {
    rerender(<VideoTile name="Ayşe Yılmaz" videoOn={false} muted quality={quality} />);
    expect(drawn()).toBeUndefined();
  }
});
