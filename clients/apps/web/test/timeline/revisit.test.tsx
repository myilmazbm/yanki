// A revisit (m3-web-switch3): the list of a conversation opened a moment ago mounts from the sizes
// it measured when the conversation was left, is placed at its end in its first resize
// observation and draws the newest rows there at once; when those sizes may no longer be true it
// measures as a first open does. A first open, an open at the first unread message and a jump
// (m3-web-open) mount the same way from sizes measured off screen. jsdom has no layout: the resize observations are driven by hand, the
// list's width and the measured sizes are stubs.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { ConversationTimeline } from '../../src/features/timeline/index.ts';
import {
  CONVERSATION,
  FakeChat,
  loadParts,
  message,
  OTHER_CONVERSATION,
  providers,
} from './chat.tsx';

beforeAll(loadParts);

/** Resize observers that report only when a test says so (jsdom has none). */
class HandDrivenResizeObserver {
  static readonly all = new Set<HandDrivenResizeObserver>();
  private readonly targets = new Set<Element>();
  constructor(private readonly callback: ResizeObserverCallback) {
    HandDrivenResizeObserver.all.add(this);
  }
  observe(target: Element): void {
    this.targets.add(target);
  }
  unobserve(target: Element): void {
    this.targets.delete(target);
  }
  disconnect(): void {
    this.targets.clear();
    HandDrivenResizeObserver.all.delete(this);
  }
  /** The timeline's own observer (of the list's scroller) reports once. */
  static reportScroller(): void {
    HandDrivenResizeObserver.report('[data-virtuoso-scroller]');
  }
  /** The timeline's observer reports that the rows' box (the feed) changed size. */
  static reportRows(): void {
    HandDrivenResizeObserver.report('[role="feed"]');
  }
  private static report(selector: string): void {
    for (const observer of [...HandDrivenResizeObserver.all])
      for (const target of observer.targets)
        if (target.matches(selector))
          observer.callback(
            [{ target, borderBoxSize: [] } as unknown as ResizeObserverEntry],
            observer,
          );
  }
}

let width = 900;

beforeEach(() => {
  HTMLElement.prototype.scrollBy = () => undefined;
  HTMLElement.prototype.scrollTo = () => undefined;
  vi.stubGlobal('ResizeObserver', HandDrivenResizeObserver);
  width = 900;
  vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockImplementation(() => width);
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  HandDrivenResizeObserver.all.clear();
});

function twoConversations(): FakeChat {
  const chat = new FakeChat();
  chat.add(...Array.from({ length: 30 }, (_, index) => message(index + 1)));
  chat.add(
    ...Array.from({ length: 5 }, (_, index) =>
      message(index + 1, {
        conversationId: OTHER_CONVERSATION,
        id: `0193a2b4-0000-7000-9000-1${String(index + 1).padStart(11, '0')}`,
        body: `other ${String(index + 1)}`,
      }),
    ),
  );
  return chat;
}

const keptBoxes = () => document.querySelectorAll('[data-kept-size]').length;
const newestRow = () => document.querySelector('[data-seq="30"]');

/** Opens the conversation, lets the list report its box, goes to the other one. */
async function openAndLeave(chat: FakeChat) {
  const view = render(<ConversationTimeline conversationId={CONVERSATION} />, {
    wrapper: providers(chat),
  });
  await screen.findByText('message 30');
  act(() => {
    HandDrivenResizeObserver.reportScroller();
  });
  view.rerender(<ConversationTimeline conversationId={OTHER_CONVERSATION} />);
  await screen.findByText('other 5');
  return view;
}

test('a revisit mounts from the kept sizes and draws the newest rows in the step that places it', async () => {
  const chat = twoConversations();
  const view = await openAndLeave(chat);

  view.rerender(<ConversationTimeline conversationId={CONVERSATION} />);
  // Mounted from the kept sizes: rows stand as boxes of their kept size until the list is placed.
  expect(keptBoxes()).toBeGreaterThan(0);
  expect(newestRow()).toBeNull();
  // The first observation places the list and draws the rows before it returns (no frame
  // between): read inside `act`, before it flushes the work queued in the callback.
  let drawn: { boxes: number; newest: boolean } | undefined;
  act(() => {
    HandDrivenResizeObserver.reportScroller();
    drawn = { boxes: keptBoxes(), newest: newestRow() !== null };
  });
  expect(drawn).toEqual({ boxes: 0, newest: true });
  expect(newestRow()).not.toBeNull();
});

test('after a change of the list width the kept sizes are not used: the list measures as a first open', async () => {
  const chat = twoConversations();
  const view = await openAndLeave(chat);

  width = 700;
  view.rerender(<ConversationTimeline conversationId={CONVERSATION} />);
  expect(keptBoxes()).toBe(0);
  expect(await screen.findByText('message 30')).not.toBeNull();
});

test('rows that changed while away are not drawn from the kept sizes', async () => {
  const chat = twoConversations();
  const view = await openAndLeave(chat);

  // A message arrived: the hooks drop the kept window, its sizes go with it.
  act(() => {
    chat.add(message(31));
  });
  view.rerender(<ConversationTimeline conversationId={CONVERSATION} />);
  expect(keptBoxes()).toBe(0);
  expect(await screen.findByText('message 31')).not.toBeNull();
});

/**
 * A layout for the first open (m3-web-open): the box the rows are measured in and the list's
 * scroller are 400 px high, every row drawn there 50 px. jsdom has no layout of its own.
 */
function stubLayout(): void {
  vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockImplementation(function (
    this: HTMLElement,
  ) {
    return this.matches('[data-measuring],[data-virtuoso-scroller]') ? 400 : 0;
  });
  // jsdom's own boxes are all empty: only the measured rows get one.
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (
    this: HTMLElement,
  ) {
    return DOMRect.fromRect({
      x: 0,
      y: 0,
      width: 800,
      height: this.matches('[data-measure-row]') ? 50 : 0,
    });
  });
}

test('a first open draws its rows once off screen, mounts from their sizes and is placed at the newest row in its first observation', async () => {
  stubLayout();
  const chat = new FakeChat();
  chat.add(...Array.from({ length: 30 }, (_, index) => message(index + 1)));
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  // Mounted from the measured sizes (never hidden, never at its top): boxes until placed.
  await waitFor(() => {
    expect(keptBoxes()).toBeGreaterThan(0);
  });
  expect(document.querySelector('[data-measuring]')).toBeNull();
  expect(newestRow()).toBeNull();
  let drawn: { boxes: number; newest: boolean } | undefined;
  act(() => {
    HandDrivenResizeObserver.reportScroller();
    drawn = { boxes: keptBoxes(), newest: newestRow() !== null };
  });
  expect(drawn).toEqual({ boxes: 0, newest: true });
});

test('a jump is placed with its target in the middle of the list, in the same step', async () => {
  stubLayout();
  const chat = new FakeChat();
  chat.add(...Array.from({ length: 30 }, (_, index) => message(index + 1)));
  render(<ConversationTimeline conversationId={CONVERSATION} targetSeq={15n} />, {
    wrapper: providers(chat),
  });
  await waitFor(() => {
    expect(keptBoxes()).toBeGreaterThan(0);
  });
  const scroller = document.querySelector<HTMLElement>('[data-virtuoso-scroller]');
  let drawn: { top: number | undefined; target: boolean } | undefined;
  act(() => {
    HandDrivenResizeObserver.reportScroller();
    drawn = {
      top: scroller?.scrollTop,
      target: document.querySelector('[data-seq="15"]') !== null,
    };
  });
  // jsdom has no header box. Above the target: the two first rows at the list's estimate (28 px,
  // off screen, not measured) and twelve measured rows of 50 px; then half the target, less half
  // the list.
  expect(drawn).toEqual({ top: 2 * 28 + 12 * 50 + 25 - 200, target: true });
});

test('an open at the first unread message is placed with that row at the top of the list, in the same step', async () => {
  stubLayout();
  const chat = new FakeChat();
  chat.add(...Array.from({ length: 30 }, (_, index) => message(index + 1)));
  // Read up to seq 9: the conversation opens at seq 10.
  chat.patch({ lastReadSeq: 9n, unread: 21n });
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await waitFor(() => {
    expect(keptBoxes()).toBeGreaterThan(0);
  });
  const scroller = document.querySelector<HTMLElement>('[data-virtuoso-scroller]');
  let drawn: { top: number | undefined; unread: boolean } | undefined;
  act(() => {
    HandDrivenResizeObserver.reportScroller();
    drawn = {
      top: scroller?.scrollTop,
      unread: document.querySelector('[data-seq="10"]') !== null,
    };
  });
  // jsdom has no header box. Above the first unread row (seq 10): nine rows at the list's estimate
  // (28 px, not measured: the stretch measured starts at that row).
  expect(drawn).toEqual({ top: 9 * 28, unread: true });
});

/**
 * The list's content (m5-timeline-open-race): `height` px, read through the scroller's
 * `scrollHeight` (jsdom has no layout).
 */
function stubContent(): { height: number } {
  const content = { height: 1500 };
  vi.spyOn(HTMLElement.prototype, 'scrollHeight', 'get').mockImplementation(function (
    this: HTMLElement,
  ) {
    return this.matches('[data-virtuoso-scroller]') ? content.height : 0;
  });
  return content;
}

test('a list at its end stays there when its rows grow under it; a reader above the end keeps the place', async () => {
  // Rows are measured as they are drawn at the open; a part drawn later (a call card's "call
  // back") makes them taller. The list was placed at its end with the newest message on it.
  stubLayout();
  const content = stubContent();
  const chat = new FakeChat();
  chat.add(...Array.from({ length: 30 }, (_, index) => message(index + 1)));
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await waitFor(() => {
    expect(keptBoxes()).toBeGreaterThan(0);
  });
  const scroller = document.querySelector<HTMLElement>('[data-virtuoso-scroller]');
  if (scroller === null) throw new Error('no list');
  act(() => {
    HandDrivenResizeObserver.reportScroller();
  });
  expect(scroller.scrollTop).toBe(1500 - 400);

  // Every row a little taller: the end moved down by 300 px, the list goes with it.
  content.height = 1800;
  act(() => {
    HandDrivenResizeObserver.reportRows();
  });
  expect(scroller.scrollTop).toBe(1800 - 400);

  // A reader who went up is not taken down by the next growth.
  scroller.scrollTop = 600;
  content.height = 2000;
  act(() => {
    HandDrivenResizeObserver.reportRows();
  });
  expect(scroller.scrollTop).toBe(600);
});

test('a list placed at its first unread message near the end follows a growth only as far as that row stays on screen', async () => {
  // Read up to seq 26: the first unread row (seq 27) and the three below it are shorter than the
  // list, so the placement stands at the list's end with that row on screen, below its top.
  // jsdom has no layout to clamp the placement with: the content is made to end where jsdom
  // places that row (456 px, the rows above it), and the row's box is put below the list's top
  // at the growth, where a placement clamped at the end leaves it.
  stubLayout();
  const content = stubContent();
  content.height = 456 + 400;
  const chat = new FakeChat();
  chat.add(...Array.from({ length: 30 }, (_, index) => message(index + 1)));
  chat.patch({ lastReadSeq: 26n, unread: 4n });
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await waitFor(() => {
    expect(keptBoxes()).toBeGreaterThan(0);
  });
  const scroller = document.querySelector<HTMLElement>('[data-virtuoso-scroller]');
  if (scroller === null) throw new Error('no list');
  act(() => {
    HandDrivenResizeObserver.reportScroller();
  });
  const placed = scroller.scrollTop;
  expect(placed).toBe(456);
  expect(document.querySelector('[data-seq="27"]')).not.toBeNull();

  // The rows grew by 300 px; the first unread row stands 120 px below the list's top. The list
  // goes down by those 120 px, not to its new end: the row stays at the top of the screen.
  const rowTop = 120;
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (
    this: HTMLElement,
  ) {
    return this.matches('[data-seq="27"]')
      ? DOMRect.fromRect({ x: 0, y: rowTop, width: 800, height: 50 })
      : DOMRect.fromRect({ x: 0, y: 0, width: 800, height: 0 });
  });
  content.height = 856 + 300;
  act(() => {
    HandDrivenResizeObserver.reportRows();
  });
  expect(scroller.scrollTop).toBe(placed + rowTop);
});
