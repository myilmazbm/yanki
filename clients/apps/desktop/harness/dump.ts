// What the open conversation's timeline held when a step of a product flow failed: the rows the virtual list had
// drawn (their place in the list, their box on the screen, the files they show with their state words, the buttons and
// links a person could press, the previews drawn and the placeholders still shown) and the list's scroll offsets. It is
// read from the page of our own window (the shell's WebView2, through the DevTools connection the flow already has),
// nothing else: no screenshot, no other window. Written as JSON into the flow's run folder; a short form joins the
// failure's message, so the result file CI uploads already says it (no artifact of its own).
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page } from 'playwright-core';

export interface DumpedFile {
  /** The file's group label: name, size and the state words the person reads. */
  readonly label: string;
  /** The picture's opener or the file's download link, by accessible name. */
  readonly controls: string[];
  /** A preview (`blob:`) drawn. */
  readonly preview: boolean;
  /** The sender's placeholder drawn. */
  readonly placeholder: boolean;
}

export interface DumpedRow {
  /** Virtuoso's item index (absolute: `firstItemIndex` based). */
  readonly index: number | null;
  readonly seq: string | null;
  /** Out of the accessibility tree (inside an `inert` or `aria-hidden` box, the list's measuring box among them). */
  readonly hidden: boolean;
  /** The row's box against the scroller's visible box (CSS px): negative top = above the visible part. */
  readonly top: number;
  readonly height: number;
  readonly files: DumpedFile[];
}

export interface TimelineDump {
  readonly at: string;
  readonly label: string;
  readonly url: string;
  readonly viewport: { readonly width: number; readonly height: number; readonly scale: number };
  readonly scroller: {
    readonly scrollTop: number;
    readonly scrollHeight: number;
    readonly clientHeight: number;
  } | null;
  readonly rows: DumpedRow[];
  readonly dialogs: string[];
  /** The timeline is measuring a placement off screen (its rows then are hidden). */
  readonly measuring: boolean;
}

/** Reads the timeline as drawn now (see the file's head). */
export async function timelineDump(page: Page, label: string): Promise<TimelineDump> {
  const drawn = await page.evaluate(() => {
    const scroller = document.querySelector<HTMLElement>('[data-virtuoso-scroller]');
    const view = scroller?.getBoundingClientRect();
    const rows = [...document.querySelectorAll<HTMLElement>('[data-row]')].map((row) => {
      const item = row.closest<HTMLElement>('[data-index]');
      const box = row.getBoundingClientRect();
      const files = [...row.querySelectorAll<HTMLElement>('[role="group"][aria-label]')]
        .filter((group) => group.closest('article') !== null)
        .map((group) => ({
          label: group.getAttribute('aria-label') ?? '',
          controls: [
            ...group.querySelectorAll<HTMLElement>('button[aria-label], a[aria-label]'),
          ].map((control) => control.getAttribute('aria-label') ?? ''),
          preview: group.querySelector('img[src^="blob:"]') !== null,
          placeholder: group.querySelector('canvas') !== null,
        }));
      return {
        index: item === null ? null : Number(item.dataset.index),
        seq: row.dataset.seq ?? null,
        hidden: row.closest('[inert], [aria-hidden="true"]') !== null,
        top: Math.round(box.top - (view?.top ?? 0)),
        height: Math.round(box.height),
        files,
      };
    });
    return {
      url: location.pathname,
      viewport: { width: innerWidth, height: innerHeight, scale: devicePixelRatio },
      scroller:
        scroller === null
          ? null
          : {
              scrollTop: Math.round(scroller.scrollTop),
              scrollHeight: scroller.scrollHeight,
              clientHeight: scroller.clientHeight,
            },
      rows,
      measuring: document.querySelector('[data-measuring]') !== null,
      dialogs: [...document.querySelectorAll('[role="dialog"]')].map(
        (dialog) => dialog.getAttribute('aria-label') ?? '',
      ),
    };
  });
  return { at: new Date().toISOString(), label, ...drawn };
}

/** One line: the scroller and, per drawn row with files, its place and each file's state words, controls and picture. */
export function shortDump(dump: TimelineDump): string {
  const s = dump.scroller;
  const rows = dump.rows
    .filter((row) => row.files.length > 0)
    .map(
      (row) =>
        `#${String(row.index)} seq ${String(row.seq)}${row.hidden ? ' hidden' : ''} top ${String(row.top)} h ${String(row.height)}: ` +
        row.files
          .map(
            (f) =>
              `[${f.label}; ${f.controls.length > 0 ? f.controls.join(' / ') : 'no control'}; ${
                f.preview ? 'preview' : f.placeholder ? 'placeholder' : 'empty'
              }]`,
          )
          .join(' '),
    );
  return (
    `${dump.label}: scroller ${s === null ? 'none' : `top ${String(s.scrollTop)} of ${String(s.scrollHeight)}, visible ${String(s.clientHeight)}`}; ` +
    `${String(dump.rows.length)} rows drawn (${dump.rows.map((r) => String(r.index)).join(',')})${dump.measuring ? ', measuring' : ''}; ` +
    (rows.length > 0 ? rows.join(' | ') : 'no row with files drawn')
  );
}

/**
 * Runs `body`; when it throws, reads the timeline of `page` once, writes it to `<folder>/<label>-dump.json` and throws
 * the same error with the short form added to its message (and to its stack, which the result file keeps).
 */
export async function withTimelineDump<T>(
  page: Page,
  folder: string,
  label: string,
  body: () => Promise<T>,
): Promise<T> {
  try {
    return await body();
  } catch (error) {
    const dump = await timelineDump(page, 'the timeline at the failure').catch(() => undefined);
    if (dump !== undefined) {
      writeFileSync(join(folder, `${label}-dump.json`), JSON.stringify(dump, null, 2));
      const added = `
  ${shortDump(dump)}`;
      if (error instanceof Error) {
        // V8 formats the stack text lazily from the message as it is at the first read: read it before the message
        // changes, so the short form ends up once in each (not twice in the stack).
        const stack = error.stack;
        error.message += added;
        if (stack !== undefined) error.stack = stack + added;
      }
    }
    throw error;
  }
}
