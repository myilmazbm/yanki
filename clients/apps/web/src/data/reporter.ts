/**
 * Client error reports (T11) through the client-errors module (`OpsApi.reportClientError`):
 * uncaught errors, rejected promises nobody handled, render errors, CSP violations, and a call's
 * device (microphone, camera, screen) that failed to open or ended by itself.
 *
 * Only while a session exists (reports before sign-in are not collected in v1). What a report
 * carries: the error's type and a scrubbed message (quoted text, e-mail addresses and URL queries
 * removed, so a message that echoes data does not carry it), the stack's frames with the app's
 * origin and URL queries removed, the source (`error`, `rejection`, `render`, `csp`), the app
 * version and the platform (`web`, `windows` in the desktop shell). Never a message body, a name, a token or the user's id (the
 * session identifies the user to the server, which scrubs again).
 *
 * Limits: a report is at most 8 KB of JSON (the stack goes first when it is longer; the server
 * takes 16 KB); at most 5 at once and then one every 20 s (the server allows 10 a minute); the same
 * error (kind, message, first frame) once in 10 minutes; at most 100 per page load. A report that
 * cannot be sent is dropped: reporting never retries or reports its own failure.
 */
import type { ClientErrorKind, ClientErrorReport } from '@yanki/core';
import { isChunkLoadError } from '../shell/chunks.ts';

export interface ReporterOptions {
  send: (report: ClientErrorReport) => Promise<void>;
  appVersion: string;
  platform: NonNullable<ClientErrorReport['platform']>;
  /** The app's origin, removed from stack frames. */
  origin: string;
  now?: () => number;
}

export type ErrorSource = 'error' | 'rejection' | 'render' | 'csp';

const MAX_MESSAGE = 300;
const MAX_STACK = 3_000;
const MAX_FRAMES = 20;
const MAX_REPORT_BYTES = 8_192;
const BURST = 5;
const REFILL_MS = 20_000;
const SAME_ERROR_MS = 10 * 60_000;
const MAX_PER_PAGE = 100;

/** Removes what a message may echo: quoted text, e-mail addresses, URL queries and fragments. */
export function scrubText(text: string): string {
  return text
    .replace(/"[^"]*"|`[^`]*`|“[^”]*”/g, '"…"')
    .replace(/'([^']*)'/g, (whole, inner: string) =>
      /^[\w$.-]{1,40}$/.test(inner) ? whole : "'…'",
    )
    .replace(/[^\s@<>()"']+@[^\s@<>()"']+\.[^\s@<>()"']+/g, '<email>')
    .replace(/(\bhttps?:\/\/[^\s?#"')]*)[?#][^\s"')]*/g, '$1');
}

function scrubStack(stack: string, origin: string): string | undefined {
  const frames = stack
    .split('\n')
    .map((line) => line.trim())
    // V8 frames start with `at`, Gecko and WebKit frames carry `@`; the first line repeats the message.
    .filter((line) => line.startsWith('at ') || line.includes('@'))
    .slice(0, MAX_FRAMES)
    // URL queries and fragments out, then the app's own origin (frames name its assets).
    .map((line) =>
      scrubText(
        line
          .replace(/[?#][^\s:)]*/g, '')
          .split(origin)
          .join(''),
      ),
    );
  if (frames.length === 0) return undefined;
  return frames.join('\n').slice(0, MAX_STACK);
}

function describe(error: unknown): { message: string; stack?: string } {
  if (error instanceof Error) {
    return {
      message: `${error.name}: ${error.message}`,
      ...(error.stack === undefined ? {} : { stack: error.stack }),
    };
  }
  // A thrown non-Error value may be anything a user typed; only its type is reported.
  return { message: `non-error value (${error === null ? 'null' : typeof error})` };
}

export class ErrorReporter {
  private readonly send: (report: ClientErrorReport) => Promise<void>;
  private readonly appVersion: string;
  private readonly platform: ReporterOptions['platform'];
  private readonly origin: string;
  private readonly now: () => number;
  private tokens = BURST;
  private refilledAt: number;
  private sentThisPage = 0;
  private readonly recent = new Map<string, number>();

  constructor(options: ReporterOptions) {
    this.send = options.send;
    this.appVersion = options.appVersion;
    this.platform = options.platform;
    this.origin = options.origin;
    this.now = options.now ?? (() => Date.now());
    this.refilledAt = this.now();
  }

  /** Reports `error`; returns whether a report was sent (false when a limit dropped it). */
  report(
    error: unknown,
    source: ErrorSource,
    kind: ClientErrorKind = 'unhandled',
    context: Readonly<Record<string, string | number | boolean>> = {},
  ): boolean {
    const described = describe(error);
    const message = scrubText(described.message).slice(0, MAX_MESSAGE);
    const stack =
      described.stack === undefined ? undefined : scrubStack(described.stack, this.origin);
    const now = this.now();
    const signature = `${kind}|${message}|${stack?.split('\n').at(0) ?? ''}`;
    const last = this.recent.get(signature);
    if (last !== undefined && now - last < SAME_ERROR_MS) return false;
    if (!this.take(now)) return false;
    this.recent.set(signature, now);
    if (this.recent.size > 200) {
      const oldest = this.recent.keys().next().value;
      if (oldest !== undefined) this.recent.delete(oldest);
    }
    let report: ClientErrorReport = {
      kind,
      message,
      occurredAt: now,
      platform: this.platform,
      appVersion: this.appVersion,
      context: { source, ...context },
      ...(stack === undefined ? {} : { stack }),
    };
    if (JSON.stringify(report).length > MAX_REPORT_BYTES) {
      const { stack: _dropped, ...rest } = report;
      report = rest;
    }
    this.send(report).catch(() => undefined);
    return true;
  }

  private take(now: number): boolean {
    if (this.sentThisPage >= MAX_PER_PAGE) return false;
    const refill = Math.floor((now - this.refilledAt) / REFILL_MS);
    if (refill > 0) {
      this.tokens = Math.min(BURST, this.tokens + refill);
      this.refilledAt += refill * REFILL_MS;
    }
    if (this.tokens < 1) return false;
    this.tokens -= 1;
    this.sentThisPage += 1;
    return true;
  }
}

/** What {@link watchErrors} listens on (`window`). */
export interface ErrorEventTarget {
  addEventListener(type: string, listener: (event: Event) => void): void;
  removeEventListener(type: string, listener: (event: Event) => void): void;
}

/** A chunk that failed to load (the shell offers a reload) is reported as `chunk_load`. */
function kindOf(error: unknown): ClientErrorKind {
  return isChunkLoadError(error) ? 'chunk_load' : 'unhandled';
}

/**
 * The browser's benign "ResizeObserver loop" notice (Chrome and Edge: "ResizeObserver loop
 * completed with undelivered notifications", older: "... limit exceeded"): an observer's callback
 * changed a layout the browser then measured again in the next frame. The virtual lists' settings
 * (resize corrections in the same frame) cause it; nothing failed. It has no error object; nothing
 * else is filtered.
 */
function isResizeObserverLoop(event: ErrorEvent): boolean {
  return (
    (event.error === null || event.error === undefined) &&
    typeof event.message === 'string' &&
    /^ResizeObserver loop (?:completed with undelivered notifications|limit exceeded)/.test(
      event.message,
    )
  );
}

/**
 * Reports the page's uncaught errors, unhandled rejections and CSP violations to `reporter`.
 * Returns the function that stops it.
 */
export function watchErrors(
  target: ErrorEventTarget,
  reporter: () => ErrorReporter | null,
): () => void {
  const onError = (event: Event) => {
    const error = (event as ErrorEvent).error as unknown;
    if (isResizeObserverLoop(event as ErrorEvent)) return;
    reporter()?.report(error ?? new Error((event as ErrorEvent).message), 'error', kindOf(error));
  };
  const onRejection = (event: Event) => {
    const reason = (event as PromiseRejectionEvent).reason as unknown;
    reporter()?.report(reason, 'rejection', kindOf(reason));
  };
  const onViolation = (event: Event) => {
    const violation = event as SecurityPolicyViolationEvent;
    let blocked = violation.blockedURI;
    try {
      // The origin only: a path or query may carry data.
      blocked = new URL(blocked).origin;
    } catch {
      // `inline`, `eval` and the like are kept as they are.
    }
    reporter()?.report(new Error('content security policy violation'), 'csp', 'csp_violation', {
      directive: violation.effectiveDirective,
      blocked: blocked.slice(0, 100),
    });
  };
  target.addEventListener('error', onError);
  target.addEventListener('unhandledrejection', onRejection);
  target.addEventListener('securitypolicyviolation', onViolation);
  return () => {
    target.removeEventListener('error', onError);
    target.removeEventListener('unhandledrejection', onRejection);
    target.removeEventListener('securitypolicyviolation', onViolation);
  };
}
