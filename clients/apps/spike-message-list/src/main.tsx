// Spike C harness page. Generates the conversation in the browser (no server, no network),
// then waits for the measurement script to call `window.spike.mount()`. Opened by hand
// (`pnpm dev`), add `?auto=1` to mount immediately.

import { createRoot } from 'react-dom/client';
import { App, PREPEND_PAGE } from './App.tsx';
import type { ListBridge } from './App.tsx';
import { FrameRecorder, vsync } from './frames.ts';
import type { FrameRecording } from './frames.ts';
import { createRandom, generateConversation, nextMessage, splitForLoaded } from './messages.ts';
import type { MessageItem } from './messages.ts';
import { readSettings } from './settings.ts';
import type { ListSettings } from './settings.ts';
import './styles.css';

export const SEED = 20261126;
/** Older history available for prepending: 100 pages. */
export const OLDER_MESSAGES = 100 * PREPEND_PAGE;

export interface PositionTrace {
  /** Milliseconds from the action to the first frame from which the position stayed final. */
  readonly settleMs: number;
  /** Largest movement of the watched row, px, over the watch window. */
  readonly maxShift: number;
  readonly ok: boolean;
}

export interface SpikeApi {
  readonly settings: ListSettings;
  readonly generateMs: number;
  readonly totalItems: number;
  viewport(): { width: number; height: number; dpr: number; listHeight: number };
  mount(): Promise<number>;
  startFrames(): void;
  stopFrames(): FrameRecording;
  /** Scroll at a constant speed (negative: up) for `ms`, one step per virtual frame. */
  recordScroll(pxPerSecond: number, ms: number): Promise<FrameRecording>;
  /** Distance scrolled since the last call, px. */
  scrolled(): number;
  loadedRange(): { firstSeq: number; lastSeq: number; count: number };
  jumpToSeq(seq: number): Promise<PositionTrace>;
  jumpToStart(): Promise<void>;
  jumpToEnd(): Promise<void>;
  prependStationary(): Promise<PositionTrace>;
  setAutoPrepend(on: boolean): void;
  prepends(): number;
  prependTimes(): number[];
  appendAtBottom(): Promise<PositionTrace>;
  appendScrolledUp(): Promise<PositionTrace>;
}

declare global {
  interface Window {
    spike: SpikeApi;
  }
}

const settings = readSettings(window.location.search);
const generateStart = performance.now();
const conversation = generateConversation(SEED, settings.loaded + OLDER_MESSAGES);
const split = splitForLoaded(conversation.items, settings.loaded);
const generateMs = performance.now() - generateStart;
const appendRandom = createRandom(SEED ^ 0x5bd1e995);

const bridge: ListBridge = {
  handle: null,
  scroller: null,
  items: () => [],
  prepend: () => 0,
  append: () => undefined,
  autoPrepend: false,
  prepends: 0,
  prependTimes: [],
};

const recorder = new FrameRecorder(document.documentElement);
let lastScrollTop = 0;
let scrolledTotal = 0;

function nextFrame(): Promise<number> {
  return vsync.frame();
}

function scroller(): HTMLElement {
  if (bridge.scroller === null) throw new Error('list not mounted');
  return bridge.scroller;
}

function rowTop(id: string): number | null {
  const element = scroller().querySelector(`[data-id="${id}"]`);
  if (element === null) return null;
  return element.getBoundingClientRect().top - scroller().getBoundingClientRect().top;
}

/** First message row whose top edge is inside the viewport. */
function anchorRow(): string {
  const top = scroller().getBoundingClientRect().top;
  for (const element of scroller().querySelectorAll<HTMLElement>('[data-id]')) {
    if (element.getBoundingClientRect().top >= top) {
      const id = element.dataset.id;
      if (id !== undefined) return id;
    }
  }
  throw new Error('no anchor row');
}

/** Same tolerance as Virtuoso's own `atBottomThreshold` default. */
function atBottom(): boolean {
  const s = scroller();
  return s.scrollHeight - s.scrollTop - s.clientHeight <= 4;
}

/** How long each operation is watched after it was triggered. */
const WATCH_MS = 600;

/**
 * Run `action`, then sample `probe` once per frame for `WATCH_MS`. The position is final when it
 * no longer changes; settle time is measured to the first frame of the final run.
 */
async function trace(
  action: () => void,
  probe: () => number | null,
): Promise<{ samples: { t: number; v: number | null }[]; t0: number }> {
  const t0 = performance.now();
  action();
  const samples: { t: number; v: number | null }[] = [];
  for (;;) {
    const t = await nextFrame();
    samples.push({ t, v: probe() });
    if (t - t0 >= WATCH_MS) break;
  }
  return { samples, t0 };
}

function settle(samples: { t: number; v: number | null }[], t0: number): number {
  const last = samples.at(-1)?.v ?? null;
  if (last === null) return Number.POSITIVE_INFINITY;
  let index = samples.length - 1;
  while (index > 0) {
    const v = samples[index - 1]?.v ?? null;
    if (v === null || Math.abs(v - last) > 1) break;
    index--;
  }
  return Math.max(0, (samples[index]?.t ?? t0) - t0);
}

function indexOfSeq(seq: number): number {
  return bridge.items().findIndex((item) => item.kind === 'msg' && item.seq === seq);
}

function lastMessage(): MessageItem {
  const items = bridge.items();
  for (let i = items.length - 1; i >= 0; i--) {
    const item = items[i];
    if (item?.kind === 'msg') return item;
  }
  throw new Error('no messages');
}

async function watchAnchor(action: () => void): Promise<PositionTrace> {
  const id = anchorRow();
  const before = rowTop(id);
  if (before === null) throw new Error('anchor vanished');
  const { samples, t0 } = await trace(action, () => rowTop(id));
  let maxShift = 0;
  for (const { v } of samples) {
    maxShift = Math.max(maxShift, v === null ? Number.POSITIVE_INFINITY : Math.abs(v - before));
  }
  return { settleMs: settle(samples, t0), maxShift, ok: maxShift <= 1 };
}

window.spike = {
  settings,
  generateMs,
  totalItems: conversation.items.length,
  viewport() {
    return {
      width: window.innerWidth,
      height: window.innerHeight,
      dpr: window.devicePixelRatio,
      listHeight: bridge.scroller?.clientHeight ?? 0,
    };
  },
  async mount() {
    const container = document.getElementById('root');
    if (container === null) throw new Error('no #root');
    const newest = conversation.items.at(-1);
    if (newest === undefined) throw new Error('empty conversation');
    const t0 = performance.now();
    createRoot(container).render(
      <App
        settings={settings}
        senders={conversation.senders}
        all={conversation.items}
        split={split}
        bridge={bridge}
      />,
    );
    for (;;) {
      await nextFrame();
      if (bridge.scroller === null) continue;
      const top = rowTop(newest.id);
      if (top !== null && atBottom()) break;
    }
    // A task posted from rAF runs after that frame was produced.
    await new Promise((resolve) => setTimeout(resolve, 0));
    const elapsed = performance.now() - t0;
    lastScrollTop = scroller().scrollTop;
    scroller().addEventListener(
      'scroll',
      () => {
        const top = scroller().scrollTop;
        scrolledTotal += Math.abs(top - lastScrollTop);
        lastScrollTop = top;
      },
      { passive: true },
    );
    return elapsed;
  },
  startFrames() {
    recorder.start();
  },
  stopFrames() {
    return recorder.stop();
  },
  async recordScroll(pxPerSecond, ms) {
    recorder.start({ scroller: scroller(), pxPerSecond });
    await new Promise((resolve) => setTimeout(resolve, ms));
    return recorder.stop();
  },
  scrolled() {
    const value = scrolledTotal;
    scrolledTotal = 0;
    return value;
  },
  loadedRange() {
    const items = bridge.items();
    let firstSeq = 0;
    for (const item of items) {
      if (item.kind === 'msg') {
        firstSeq = item.seq;
        break;
      }
    }
    return { firstSeq, lastSeq: lastMessage().seq, count: items.length };
  },
  async jumpToSeq(seq) {
    const index = indexOfSeq(seq);
    if (index < 0) throw new Error(`seq ${String(seq)} not loaded`);
    const id = `m-${String(seq)}`;
    const { samples, t0 } = await trace(
      () => bridge.handle?.scrollToIndex({ index, align: 'center' }),
      () => rowTop(id),
    );
    const settleMs = settle(samples, t0);
    const final = samples.at(-1)?.v ?? null;
    const visible = final !== null && final >= 0 && final < scroller().clientHeight;
    return { settleMs, maxShift: 0, ok: visible };
  },
  async jumpToStart() {
    bridge.handle?.scrollToIndex({ index: 0, align: 'start' });
    for (let i = 0; i < 30; i++) await nextFrame();
  },
  async jumpToEnd() {
    bridge.handle?.scrollToIndex({ index: 'LAST', align: 'end' });
    for (let i = 0; i < 30; i++) await nextFrame();
  },
  prependStationary() {
    return watchAnchor(() => bridge.prepend(PREPEND_PAGE));
  },
  setAutoPrepend(on) {
    bridge.autoPrepend = on;
  },
  prepends() {
    return bridge.prepends;
  },
  prependTimes() {
    return bridge.prependTimes;
  },
  async appendAtBottom() {
    const message = nextMessage(appendRandom, lastMessage(), conversation.senders.length);
    const { samples, t0 } = await trace(
      () => {
        bridge.append(message);
      },
      () => {
        const top = rowTop(message.id);
        return top !== null && atBottom() ? 0 : null;
      },
    );
    const first = samples.find((s) => s.v === 0);
    const settleMs = first === undefined ? Number.POSITIVE_INFINITY : first.t - t0;
    return { settleMs, maxShift: 0, ok: first !== undefined && samples.at(-1)?.v === 0 };
  },
  async appendScrolledUp() {
    const message = nextMessage(appendRandom, lastMessage(), conversation.senders.length);
    const result = await watchAnchor(() => {
      bridge.append(message);
    });
    return { ...result, ok: result.ok && !atBottom() };
  },
};

if (new URLSearchParams(window.location.search).get('auto') === '1') {
  void window.spike.mount();
}
