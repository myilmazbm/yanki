// A DevTools connection of our own to the shell's page (no Playwright): Playwright emulates the focus of every page it
// attaches to, so `document.hasFocus()` and the focus events it shows are its own, not what the page believes. This one
// only reads: the page's visibility and focus, and the events a recorder script reports on the console.
import { setTimeout as sleep } from 'node:timers/promises';
import { Failure } from './lib.ts';

/** Records the page's visibility and focus events (and IndexedDB transactions ending after the page became hidden). */
const RECORDER = `(() => {
  if (window.__yankiObserved) return;
  window.__yankiObserved = true;
  let hiddenAt = null;
  const note = (name, extra) => {
    const e = { name, t: performance.timeOrigin + performance.now(), vis: document.visibilityState, focus: document.hasFocus(), ...(extra || {}) };
    console.debug('YANKI-OBS ' + JSON.stringify(e));
  };
  document.addEventListener('visibilitychange', () => {
    hiddenAt = document.visibilityState === 'hidden' ? performance.now() : null;
    note('visibilitychange');
  }, true);
  window.addEventListener('blur', () => note('blur'), true);
  window.addEventListener('focus', () => note('focus'), true);
  window.addEventListener('pagehide', () => note('pagehide'), true);
  const original = IDBDatabase.prototype.transaction;
  IDBDatabase.prototype.transaction = function (...args) {
    const tx = original.apply(this, args);
    if (hiddenAt !== null) {
      const startedMs = performance.now() - hiddenAt;
      tx.addEventListener('complete', () => note('idb-complete', { startedMs, endedMs: performance.now() - hiddenAt }));
    }
    return tx;
  };
  note('recorder');
})();`;

export interface Observed {
  readonly name: string;
  /** ms since the epoch. */
  readonly t: number;
  readonly vis: string;
  readonly focus: boolean;
  readonly startedMs?: number;
  readonly endedMs?: number;
}

export interface PageState {
  readonly visibilityState: string;
  readonly hasFocus: boolean;
}

export class Observer {
  private readonly ws: WebSocket;
  private id = 0;
  private readonly waiting = new Map<number, (value: unknown) => void>();
  readonly events: Observed[] = [];
  closedAt: number | null = null;

  private constructor(ws: WebSocket) {
    this.ws = ws;
    ws.onmessage = (m) => {
      const msg = JSON.parse(String(m.data)) as {
        id?: number;
        result?: unknown;
        error?: unknown;
        method?: string;
        params?: { args?: { value?: unknown }[] };
      };
      if (msg.id !== undefined) this.waiting.get(msg.id)?.(msg.result ?? { error: msg.error });
      if (msg.method === 'Runtime.consoleAPICalled') {
        const value = msg.params?.args?.[0]?.value;
        const text = typeof value === 'string' ? value : '';
        if (text.startsWith('YANKI-OBS ')) this.events.push(JSON.parse(text.slice(10)) as Observed);
      }
    };
    ws.onclose = () => {
      this.closedAt = Date.now();
    };
  }

  /** Connects to the page whose address starts with `prefix` and puts the recorder in it (and in every next document). */
  static async open(port: number, prefix: string, timeoutMs = 30_000): Promise<Observer> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      try {
        const list = (await (await fetch(`http://127.0.0.1:${String(port)}/json/list`)).json()) as {
          type: string;
          url: string;
          webSocketDebuggerUrl: string;
        }[];
        const target = list.find((t) => t.type === 'page' && t.url.startsWith(prefix));
        if (target !== undefined) {
          const ws = new WebSocket(target.webSocketDebuggerUrl);
          await new Promise((ok, fail) => {
            ws.onopen = ok;
            ws.onerror = fail;
          });
          const observer = new Observer(ws);
          await observer.send('Runtime.enable');
          await observer.send('Page.enable');
          await observer.send('Page.addScriptToEvaluateOnNewDocument', { source: RECORDER });
          await observer.eval(RECORDER);
          return observer;
        }
      } catch {
        // Not yet.
      }
      if (Date.now() > deadline) throw new Failure(`no page at ${prefix}`);
      await sleep(250);
    }
  }

  send(method: string, params: Record<string, unknown> = {}): Promise<unknown> {
    const id = ++this.id;
    this.ws.send(JSON.stringify({ id, method, params }));
    return Promise.race([
      new Promise((ok) => this.waiting.set(id, ok)),
      sleep(10_000).then(() => ({ timeout: method })),
    ]);
  }

  async eval(expression: string): Promise<unknown> {
    const r = (await this.send('Runtime.evaluate', {
      expression,
      returnByValue: true,
      awaitPromise: true,
    })) as { result?: { value?: unknown } };
    return r.result?.value;
  }

  async state(): Promise<PageState> {
    return (await this.eval(
      '({ visibilityState: document.visibilityState, hasFocus: document.hasFocus() })',
    )) as PageState;
  }

  close(): void {
    this.ws.close();
  }
}
