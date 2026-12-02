// In-page half of the web measurement (docs/m3-plan.md section 6, "Web"). Injected into every page
// of the measured app before its own scripts run (`addInitScript`); it never ships with the app.
//
// Times come from the page's own clock (`performance.now()`, zero at the start of navigation) and
// frames from the browser's frame clock (requestAnimationFrame), never from React. The frame
// recorder is Spike C's (apps/spike-message-list/src/frames.ts): a virtual 60 Hz vsync over an
// unthrottled browser, the frame-to-frame position of a followed row against the applied scroll
// step to see a jump.
(() => {
  const FRAME_MS = 1000 / 60;
  const SLACK_MS = 2;

  /** Resolves after the frame that contains the current DOM has been painted. */
  function afterPaint() {
    return new Promise((resolve) => {
      requestAnimationFrame(() => {
        requestAnimationFrame(() => resolve(performance.now()));
      });
    });
  }

  /** Resolves with the paint time of the first moment `test()` holds (checked on DOM changes). */
  function when(test, timeoutMs = 60_000) {
    return new Promise((resolve, reject) => {
      const done = () => {
        observer.disconnect();
        clearTimeout(timer);
        afterPaint().then(resolve, reject);
      };
      const observer = new MutationObserver(() => {
        if (test()) done();
      });
      const timer = setTimeout(() => {
        observer.disconnect();
        reject(new Error('timed out'));
      }, timeoutMs);
      if (test()) done();
      else observer.observe(document, { childList: true, subtree: true, attributes: true });
    });
  }

  // ---- Cold start: recorded from the first script of the page on. `documentAt` is when the page's
  // HTML had arrived: a new browser process sometimes waits about a second before it even starts
  // the navigation's request (navigation timing: `fetchStart` → `domainLookupStart`), which is the
  // browser's, not the app's; the time after it is the app's own part.
  // The conversation list's first row (section 6: 500 ms from the local store) is recorded on its
  // own; a build without the timeline on the route (before m3-web-stitch) leaves the timeline's
  // times `null` after `TIMELINE_WAIT_MS` instead of hanging.
  const TIMELINE_WAIT_MS = 15_000;
  const cold = { firstRow: null, ready: null, documentAt: null, listRow: null };
  const optional = (promise) => promise.catch(() => null);
  const listRowShown = () => document.querySelector('[role="list"] a[href^="/chat/"]') !== null;
  const coldStart = (async () => {
    await new Promise((resolve) => {
      if (document.body !== null) resolve();
      else document.addEventListener('DOMContentLoaded', () => resolve(), { once: true });
    });
    cold.documentAt = performance.getEntriesByType('navigation')[0]?.responseEnd ?? 0;
    const list = optional(when(listRowShown, TIMELINE_WAIT_MS)).then((at) => {
      cold.listRow = at;
    });
    cold.firstRow = await optional(
      when(() => document.querySelector('[data-row]') !== null, TIMELINE_WAIT_MS),
    );
    cold.ready =
      cold.firstRow === null
        ? null
        : await optional(
            when(() => {
              const field = document.querySelector('textarea');
              return (
                field !== null && !field.disabled && document.querySelector('[data-row]') !== null
              );
            }, TIMELINE_WAIT_MS),
          );
    await list;
    return cold;
  })();

  // ---- Virtual 60 Hz vsync and the frame recorder (Spike C).
  class VirtualVsync {
    listeners = new Set();
    running = false;
    origin = 0;
    next = 0;
    parity = false;
    marker = null;
    subscribe(listener) {
      this.listeners.add(listener);
      if (!this.running) this.begin();
      return () => this.listeners.delete(listener);
    }
    begin() {
      if (this.marker === null) {
        this.marker = document.createElement('div');
        this.marker.style.cssText = 'position:fixed;left:0;top:0;width:1px;height:1px;';
        document.body.append(this.marker);
      }
      this.running = true;
      this.origin = performance.now();
      this.next = this.origin + FRAME_MS;
      requestAnimationFrame(this.tick);
    }
    tick = (stamp) => {
      if (this.listeners.size === 0) {
        this.running = false;
        return;
      }
      this.parity = !this.parity;
      this.marker.style.transform = this.parity ? 'translateX(1px)' : '';
      if (stamp >= this.next - SLACK_MS) {
        const from = Math.max(stamp, this.next);
        this.next =
          this.origin + (Math.floor((from - this.origin) / FRAME_MS + 1e-6) + 1) * FRAME_MS;
        for (const listener of [...this.listeners]) listener(stamp);
      }
      requestAnimationFrame(this.tick);
    };
  }
  const vsync = new VirtualVsync();

  const longFrames = [];
  let recordingLong = false;
  if (PerformanceObserver.supportedEntryTypes.includes('long-animation-frame')) {
    new PerformanceObserver((list) => {
      if (!recordingLong) return;
      for (const entry of list.getEntries())
        longFrames.push({ start: entry.startTime, duration: entry.duration });
    }).observe({ type: 'long-animation-frame', buffered: false });
  }

  /** The timeline's scroller (the conversation list beside it is a virtual list too). */
  function scroller() {
    return document.querySelector('[role="feed"]')?.closest('[data-virtuoso-scroller]') ?? null;
  }

  function pickRow(element, viewTop) {
    const middle = element.clientHeight / 3;
    for (const row of element.querySelectorAll('[data-item-index]'))
      if (row.getBoundingClientRect().top - viewTop >= middle) return row;
    return null;
  }

  /** The lowest `data-item-index` rendered: falls by the number of rows each prepend added. */
  function firstIndex(element) {
    let lowest = Infinity;
    for (const row of element.querySelectorAll('[data-item-index]'))
      lowest = Math.min(lowest, Number(row.getAttribute('data-item-index')));
    return lowest;
  }

  /**
   * Records virtual frames for `ms`; with `pxPerSecond` it scrolls the timeline one time-based
   * step per frame (negative: up) and follows a row to see jumps.
   */
  function record(ms, pxPerSecond) {
    const element = scroller();
    const stamps = [];
    let maxRows = 0;
    let maxDomNodes = 0;
    let maxJumpPx = 0;
    let jumpFrames = 0;
    const jumps = [];
    let tracked = null;
    let trackedTop = 0;
    let applied = 0;
    let last = -1;
    let remainder = 0;
    let scrolled = 0;
    const lowestBefore = element === null ? 0 : firstIndex(element);
    longFrames.length = 0;
    recordingLong = true;
    return new Promise((resolve) => {
      const started = performance.now();
      const off = vsync.subscribe((stamp) => {
        if (element !== null && pxPerSecond !== undefined) {
          const viewTop = element.getBoundingClientRect().top;
          if (tracked !== null && tracked.isConnected) {
            const top = tracked.getBoundingClientRect().top - viewTop;
            const jump = Math.abs(top - (trackedTop - applied));
            if (jump > maxJumpPx) maxJumpPx = jump;
            if (jump > 1) {
              jumpFrames += 1;
              if (jumps.length < 50)
                jumps.push({
                  t: Math.round(stamp - started),
                  px: Math.round(top - (trackedTop - applied)),
                });
            }
            trackedTop = top;
            if (top < 0 || top > element.clientHeight * 0.75) tracked = null;
          } else {
            tracked = null;
          }
          if (tracked === null) {
            tracked = pickRow(element, viewTop);
            if (tracked !== null) trackedTop = tracked.getBoundingClientRect().top - viewTop;
          }
          applied = 0;
          if (last >= 0) {
            const delta = (pxPerSecond * (stamp - last)) / 1000 + remainder;
            const whole = Math.trunc(delta);
            remainder = delta - whole;
            const before = element.scrollTop;
            if (whole !== 0) element.scrollBy(0, whole);
            applied = element.scrollTop - before;
            scrolled += Math.abs(whole);
          }
        }
        last = stamp;
        if (stamps.push(stamp) % 10 === 1) {
          maxDomNodes = Math.max(maxDomNodes, document.getElementsByTagName('*').length);
          if (element !== null)
            maxRows = Math.max(maxRows, element.querySelectorAll('[data-item-index]').length);
        }
        if (stamp - started >= ms) {
          off();
          recordingLong = false;
          resolve({
            stamps,
            maxRows,
            maxDomNodes,
            maxJumpPx,
            jumpFrames,
            jumps,
            scrolledPx: scrolled,
            rowsPrepended: element === null ? 0 : lowestBefore - firstIndex(element),
            longFrames: [...longFrames],
          });
        }
      });
    });
  }

  /** Client-side navigation to `path` (the router follows `popstate`); returns its start time. */
  function navigate(path) {
    const started = performance.now();
    history.pushState(history.state, '', path);
    dispatchEvent(new PopStateEvent('popstate', { state: history.state }));
    return started;
  }

  /** The timeline feeds in the DOM now (taken before a navigation, see {@link freshRow}). */
  function feeds() {
    return new Set(document.querySelectorAll('[role="feed"]'));
  }

  /**
   * Whether a row matching `selector` is drawn in a feed that was not in `before`: the list the
   * navigation drew. The timeline remounts its feed for another conversation (keyed by its id) and
   * for every new placement (keyed by the placement's epoch, a jump included), so a row of the
   * previous conversation, or of the previous placement, never matches. Rows of every seeded
   * conversation share their newest `seq`: matching on `seq` alone found the previous
   * conversation's row whenever it was still on screen when the path changed.
   */
  function freshRow(selector, before) {
    // Only the new feeds are searched: the old one's rows are never walked inside the measured time.
    for (const feed of document.querySelectorAll('[role="feed"]'))
      if (!before.has(feed) && feed.querySelector(selector) !== null) return true;
    return false;
  }

  /**
   * Navigates and resolves when the row with `seq` of the list the navigation opened is painted;
   * the time since the navigation (the path change).
   */
  async function open(path, seq) {
    const before = feeds();
    const started = navigate(path);
    const painted = await when(() => freshRow(`[data-seq="${seq}"]`, before));
    return painted - started;
  }

  /** How many timeline rows the DOM holds now (the virtual list renders a part of the window). */
  function timelineRows() {
    return document.querySelectorAll('[data-row]').length;
  }

  /** Writes `text` into the field and presses Enter; time until the pending row is painted. */
  async function send(text) {
    const field = document.querySelector('textarea');
    const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set;
    setter.call(field, text);
    field.dispatchEvent(new Event('input', { bubbles: true }));
    await afterPaint();
    const before = document.querySelectorAll('[data-row^="c:"]').length;
    const started = performance.now();
    field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    const painted = await when(() =>
      [...document.querySelectorAll('[data-row]')].some((row) => row.textContent.includes(text)),
    );
    return { ms: painted - started, before };
  }

  // ---- The split of one open (`measure.mjs --split`, diagnostic): what happens between the path
  // change and the paint. Every batch of DOM changes (a React commit's mutations arrive as one
  // observer callback) and every IndexedDB read is stamped while a split is being taken; the
  // browser trace that `measure.mjs` takes at the same time adds the main thread's script, style,
  // layout and paint. The extra observer costs a little: a split's total is not the open's time.
  // The IndexedDB reads are wrapped only once the first split starts (each read creates its request
  // when it is made, so wrapping then is enough): a run without --split reads through the browser's
  // own methods, as the recorded lines always did.
  const split = { on: false, before: new Set(), seq: '', marks: [], reads: [], stamping: false };
  function stampReads() {
    if (split.stamping) return;
    split.stamping = true;
    for (const proto of [IDBObjectStore.prototype, IDBIndex.prototype]) {
      for (const method of [
        'get',
        'getAll',
        'getAllKeys',
        'openCursor',
        'openKeyCursor',
        'count',
      ]) {
        const original = proto[method];
        if (typeof original !== 'function') continue;
        proto[method] = function stamped(...args) {
          const request = original.apply(this, args);
          if (split.on) {
            const read = { method, start: performance.now(), end: null, last: null };
            split.reads.push(read);
            request.addEventListener('success', () => {
              const now = performance.now();
              read.end ??= now;
              read.last = now;
            });
          }
          return request;
        };
      }
    }
  }
  const splitObserver = new MutationObserver((records) => {
    if (!split.on) return;
    let feed = null;
    for (const candidate of document.querySelectorAll('[role="feed"]'))
      if (!split.before.has(candidate)) feed = candidate;
    split.marks.push({
      t: performance.now(),
      records: records.length,
      feed: feed !== null,
      rows: feed === null ? 0 : feed.querySelectorAll('[data-row]').length,
      row: feed !== null && feed.querySelector(`[data-seq="${split.seq}"]`) !== null,
      // A spinner of the timeline or the route ("loading"), not the feed's own busy flag.
      spinner: document.querySelector('[aria-busy="true"]:not([role="feed"])') !== null,
    });
  });

  /**
   * {@link open} with the split: the same bracket (the path change to the paint of the frame that
   * holds a row of the newly drawn feed), plus the stamps above. `index` names the user-timing marks
   * the trace is aligned on.
   */
  async function openSplit(path, seq, index) {
    stampReads();
    split.before = feeds();
    split.seq = String(seq);
    split.marks = [];
    split.reads = [];
    split.on = true;
    splitObserver.observe(document, { childList: true, subtree: true, attributes: true });
    performance.mark(`split-nav-${String(index)}`);
    const started = navigate(path);
    const painted = await when(() => freshRow(`[data-seq="${String(seq)}"]`, split.before));
    split.on = false;
    splitObserver.disconnect();
    performance.mark(`split-end-${String(index)}`);
    return { started, painted, marks: split.marks, reads: split.reads };
  }

  window.__perf = {
    coldStart,
    record,
    navigate,
    open,
    openSplit,
    feeds,
    freshRow,
    send,
    afterPaint,
    when,
    scroller,
    timelineRows,
  };
})();
