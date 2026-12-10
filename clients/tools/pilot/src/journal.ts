// The pilot's journal: one JSON event per line, a file per UTC day. It is the rig's own record
// (who was open when, what failed, what was done about it, which build ran, every interruption);
// the loss itself is judged by the product's audit, never from here. No message body, no token.
import { appendFileSync, existsSync, mkdirSync, readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { utcDay } from './layout.ts';

export type EventKind =
  /** The supervisor started (build, options) or ended by a stop. */
  | 'supervisor-start'
  | 'supervisor-stop'
  /** A start found the previous supervisor gone without a stop (crash, reboot, killed). */
  | 'supervisor-lost'
  | 'node-start'
  /** The node ended; `expected` false is an interruption (it is started again). */
  | 'node-exit'
  /** A reservation of the machine paused the pilot, and its end. */
  | 'pause'
  | 'unpause'
  | 'upgrade'
  /** A person's browser has the app open (`open` at load, `alive` every ten minutes). */
  | 'open'
  | 'alive'
  | 'closed'
  /**
   * A scripted action finished; `ok` false is a failure the person met. A failure carries what is
   * needed to judge it (docs/m3-pilot.md §5, findings 14 to 18), read before the person does
   * anything about it: `error` (Playwright's first line, the step a multi-step action names in
   * front of it, the locator waited for, the call log's last telling line), `callLog` (the call
   * log's tail: the checks that did not pass, an element that took the pointer reduced to its tag,
   * role, row key and class), `where` (the route, ids replaced), `conversation` (`direct`,
   * `group`, `channel`, `none`), `rows` (rows drawn in the timeline; `threadRows` in the open
   * thread), `open` (`dialog`, `menu`, `thread`, `tooltip`, `picker`, `new-messages` when shown),
   * `target` (the chosen row: its key and `own`, `mention`, `threadRoot`, `newest`) and
   * `pointerOnTarget` (whether the browser had the pointer over that row). No message text, no
   * person's name, nothing of the machine.
   */
  | 'action'
  /**
   * What the person did about a failure (send again, dismiss and redo, reload, relaunch). A redo
   * of a failed action (`did it again`, or `failed` with the same fields as a failed action) says
   * with `againTarget` whether it went to the `same` row, `another` (then its `target`) or `none`.
   * `send again` says with `thread` whether the failed send was a reply in the thread pane.
   */
  | 'recovery'
  /** A send the person tried again three times and then left failed (the rig never deletes it). */
  | 'failed-send-left'
  /** A send first seen failed ("Gönderilemedi") on a person's screen, resolved later or not. */
  | 'failed-send-seen'
  /**
   * A write done offline in a scripted network break (a send, a delete), judged by its row once
   * the connection was back: `outcome` done, queued, refused, unseen (a delete's stub not on the
   * screen) or unjudged (the client was told to stop before it could be judged).
   */
  | 'offline-write'
  /** A write the app still held for the connection when its action ended, judged later. */
  | 'settled'
  /** A seat left offline too long was given its network back by the supervisor. */
  | 'seat-restored'
  /** An uncaught error in a page or a browser that ended. */
  | 'page-error'
  | 'browser-exit'
  | 'seat'
  | 'evidence'
  | 'problem';

export interface JournalEvent {
  readonly at: string;
  readonly kind: EventKind;
  readonly [field: string]: unknown;
}

export class Journal {
  readonly #dir: string;

  constructor(dir: string) {
    this.#dir = dir;
    mkdirSync(dir, { recursive: true });
  }

  /** Writes an event; `at` other than now files it under that moment's UTC day. */
  write(kind: EventKind, fields: Record<string, unknown> = {}, at = new Date()): void {
    const line = `${JSON.stringify({ at: at.toISOString(), kind, ...fields })}\n`;
    try {
      appendFileSync(join(this.#dir, `${utcDay(at)}.jsonl`), line);
    } catch {
      // A full disk or a file held for a moment: the journal is not worth stopping the pilot for.
    }
  }

  /** The events of one UTC day, in order. */
  read(day: string): JournalEvent[] {
    const file = join(this.#dir, `${day}.jsonl`);
    if (!existsSync(file)) return [];
    const events: JournalEvent[] = [];
    for (const line of readFileSync(file, 'utf8').split('\n')) {
      if (line.trim() === '') continue;
      try {
        events.push(JSON.parse(line) as JournalEvent);
      } catch {
        // A line cut by a crash.
      }
    }
    return events;
  }

  days(): string[] {
    if (!existsSync(this.#dir)) return [];
    return readdirSync(this.#dir)
      .filter((name) => /^\d{4}-\d{2}-\d{2}\.jsonl$/.test(name))
      .map((name) => name.slice(0, 10))
      .sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
  }

  /** The last `count` events of the day that match `kinds` (all when empty). */
  tail(day: string, count: number, kinds: readonly EventKind[] = []): JournalEvent[] {
    const events = this.read(day).filter(
      (event) => kinds.length === 0 || kinds.includes(event.kind),
    );
    return events.slice(-count);
  }
}
