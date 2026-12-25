// What a page did with its devices, kept so that a failed flow says why a camera, a microphone or a screen did not
// open (m5-rig-device-evidence; docs/m5-plan.md P63, P64, P74). Until then a failed run left only the sentence on the
// screen: the page's own report of the browser's error went with the run's database.
//
// Kept for every page of a context: each `getUserMedia` and `getDisplayMedia` call (its time, the constraints' names,
// never a value of theirs: a device's id is one), what it gave (the tracks' kinds) or the error's name and message,
// each `ended` event of a track it gave, and the body of each `operation_failed` report the page sent
// (`POST /api/v1/client-errors`). No device label and nobody's name: a page is named by its user's number in the seed.
//
// Shared by the web flows and the desktop harness; types only from Playwright.
import type { BrowserContext, Page } from '@playwright/test';

/** One line of the record. */
export interface DeviceEvent {
  /** `Date.now()`: of the page, or of the runner for a report. */
  readonly at: number;
  /** Whose page (`person 88, page 1`; of the same person's second context `person 88 (context 2), page 1`). */
  readonly page: string;
  readonly what: string;
}

const REPORTS = '/api/v1/client-errors';

/** How many contexts each name has in a record: two devices of one person are told apart. */
const contextsOf = new WeakMap<DeviceEvent[], Map<string, number>>();

/**
 * Adds to `kept` what every document of `context` does with its devices from now on (documents already open are not
 * seen). The page gets what it would have got: the browser's own promise itself, looked at from the side, so the same
 * stream, tracks and error at the same time. Two things differ, and neither is seen by a page that handles its
 * errors and stops its tracks: a refusal nobody handled would not be reported as unhandled (the media library handles
 * its own), and a live track the page dropped without stopping it stays until it ends (as the library's own `ended`
 * listener keeps it).
 */
export async function recordDevices(
  context: BrowserContext,
  who: string,
  kept: DeviceEvent[],
): Promise<void> {
  const contexts = contextsOf.get(kept) ?? new Map<string, number>();
  contextsOf.set(kept, contexts);
  const nth = (contexts.get(who) ?? 0) + 1;
  contexts.set(who, nth);
  const name = nth === 1 ? who : `${who} (context ${String(nth)})`;
  const pages: Page[] = [];
  const nameOf = (page: Page | undefined): string => {
    if (page === undefined) return name;
    if (!pages.includes(page)) pages.push(page);
    return `${name}, page ${String(pages.indexOf(page) + 1)}`;
  };
  await context.exposeBinding('__yankiE2eDevices', ({ page }, at: number, what: string) => {
    kept.push({ at, page: nameOf(page), what });
  });
  context.on('page', nameOf);
  context.on('request', (request) => {
    if (request.method() !== 'POST' || new URL(request.url()).pathname !== REPORTS) return;
    const body = request.postData() ?? '';
    if (!body.includes('"operation_failed"')) return;
    let page: Page | undefined;
    try {
      page = request.frame().page();
    } catch {
      // Not a page's own request.
    }
    kept.push({ at: Date.now(), page: nameOf(page), what: `reported ${body}` });
  });
  await context.addInitScript(() => {
    // Absent where the origin is not secure (about:blank).
    const prototype = (window as { MediaDevices?: typeof MediaDevices }).MediaDevices?.prototype;
    if (prototype === undefined) return;
    const tell = (at: number, what: string) => {
      try {
        const binding = window as {
          __yankiE2eDevices?: (at: number, what: string) => Promise<void>;
        };
        void binding.__yankiE2eDevices?.(at, what).catch(() => undefined);
      } catch {
        // The binding is gone (the desktop harness detached): the page must not notice.
      }
    };
    const askedFor = (constraints: MediaStreamConstraints | undefined) =>
      (['audio', 'video'] as const)
        .filter((kind) => Boolean(constraints?.[kind]))
        .map((kind) => {
          const value = constraints?.[kind];
          return typeof value === 'object' ? `${kind} (${Object.keys(value).join(', ')})` : kind;
        })
        .join(' and ');
    let calls = 0;
    for (const name of ['getUserMedia', 'getDisplayMedia'] as const) {
      const original = Object.getOwnPropertyDescriptor(prototype, name);
      const ask = original?.value as
        ((this: MediaDevices, ...args: unknown[]) => Promise<MediaStream>) | undefined;
      if (original === undefined || ask === undefined) continue;
      // On the prototype, under whatever a flow or a page puts on `navigator.mediaDevices` itself.
      Object.defineProperty(prototype, name, {
        ...original,
        value(this: MediaDevices, ...args: unknown[]) {
          const at = Date.now();
          const answer = ask.apply(this, args);
          calls += 1;
          const call = `${name} #${String(calls)}`;
          tell(
            at,
            `${call} asked: ${askedFor(args[0] as MediaStreamConstraints | undefined) || 'nothing named'}`,
          );
          const after = () => `after ${String(Date.now() - at)} ms`;
          answer.then(
            (stream) => {
              const tracks = stream.getTracks();
              tell(
                Date.now(),
                `${call} opened ${after()}: ${tracks.map((t) => t.kind).join(', ')}`,
              );
              for (const track of tracks)
                track.addEventListener('ended', () => {
                  tell(Date.now(), `${call}: its ${track.kind} track ended by itself ${after()}`);
                });
            },
            (error: unknown) => {
              const { name: errorName, message } = error as Partial<Error>;
              tell(
                Date.now(),
                `${call} refused ${after()}: ${String(errorName)}: ${String(message)}`,
              );
            },
          );
          return answer;
        },
      });
    }
  });
}

/** The record as lines, in the order of their times. */
export function deviceLines(kept: readonly DeviceEvent[]): string[] {
  return [...kept]
    .sort((a, b) => a.at - b.at)
    .map(({ at, page, what }) => `${new Date(at).toISOString().slice(11, 23)}Z ${page}: ${what}`);
}
