// A DevTools connection of our own to the shell's page (no Playwright): Playwright emulates the focus of every page it
// attaches to, so `document.hasFocus()` and the focus events it shows are its own, not what the page believes. This one
// only reads: the page's visibility and focus, and the events a recorder script reports on the console.
import { setTimeout as sleep } from 'node:timers/promises';
import { Failure } from './lib.ts';

/**
 * Records the page's visibility and focus events. On the window, in the capture phase: registered first, it runs before
 * any listener of the page (the time is when the page learnt it).
 */
const RECORDER = `(() => {
  if (window.__yankiObserved) return;
  window.__yankiObserved = true;
  const note = (name) => {
    const e = { name, t: performance.timeOrigin + performance.now(), vis: document.visibilityState, focus: document.hasFocus() };
    console.debug('YANKI-OBS ' + JSON.stringify(e));
  };
  window.addEventListener('visibilitychange', () => note('visibilitychange'), true);
  window.addEventListener('blur', () => note('blur'), true);
  window.addEventListener('focus', () => note('focus'), true);
  window.addEventListener('pagehide', () => note('pagehide'), true);
  note('recorder');
})();`;

export interface Observed {
  readonly name: string;
  /** ms since the epoch. */
  readonly t: number;
  readonly vis: string;
  readonly focus: boolean;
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
  /** Uncaught errors of the page while this connection was open (the text only). */
  readonly errors: string[] = [];
  closedAt: number | null = null;

  private constructor(ws: WebSocket) {
    this.ws = ws;
    ws.onmessage = (m) => {
      const msg = JSON.parse(String(m.data)) as {
        id?: number;
        result?: unknown;
        error?: unknown;
        method?: string;
        params?: {
          args?: { value?: unknown }[];
          exceptionDetails?: { text?: string; exception?: { description?: string } };
        };
      };
      if (msg.id !== undefined) this.waiting.get(msg.id)?.(msg.result ?? { error: msg.error });
      if (msg.method === 'Runtime.consoleAPICalled') {
        const value = msg.params?.args?.[0]?.value;
        const text = typeof value === 'string' ? value : '';
        if (text.startsWith('YANKI-OBS ')) this.events.push(JSON.parse(text.slice(10)) as Observed);
      }
      if (msg.method === 'Runtime.exceptionThrown') {
        const details = msg.params?.exceptionDetails;
        this.errors.push(details?.exception?.description ?? details?.text ?? 'exception');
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
