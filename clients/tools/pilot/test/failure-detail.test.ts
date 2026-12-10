// What a failed action leaves in the journal (docs/m3-pilot.md §5, findings 15 to 18): the call
// log's tail names the check that did not pass and the element that took the pointer, without a
// message body or a person's label; a step with several waits says which wait stopped.
import { describe, expect, it } from 'vitest';
import { callLogTail, namedStep, shortError } from '../src/match.ts';

const DIM = `${String.fromCharCode(27)}[2m`;
const UNDIM = `${String.fromCharCode(27)}[22m`;

/** A hover's timeout as playwright-core 1.65 throws it: the call log dimmed in the message, and in `log`. */
function hoverTimeout(): Error {
  const log = [
    "  - waiting for getByRole('feed', { name: 'Mesajlar' }).getByRole('article', { description: 'Toplantı rapor #3-14' })",
    '    - locator resolved to <article tabindex="-1" aria-labelledby="r1">Toplantı rapor #3-14</article>',
    '  - attempting hover action',
    '    2 × waiting for element to be visible and stable',
    '      - element is visible and stable',
    '      - scrolling into view if needed',
    '      - done scrolling',
    '      - <button aria-label="Ada Yılmaz ile sohbet" class="pointer-events-auto shadow-popover inline-flex items-center gap-1 rounded-md px-2">3 yeni mesaj</button> intercepts pointer events',
    '    - retrying hover action',
    '    - waiting 20ms',
    '      - element is visible and stable',
    '      - <button aria-label="Ada Yılmaz ile sohbet" class="pointer-events-auto shadow-popover inline-flex items-center gap-1 rounded-md px-2">3 yeni mesaj</button> intercepts pointer events',
    '    - retrying hover action',
    '      - waiting 500ms',
  ];
  const error = new Error(
    `locator.hover: Timeout 30000ms exceeded.\nCall log:\n${log.map((line) => `${DIM}${line}${UNDIM}`).join('\n')}\n`,
  );
  return Object.assign(error, { log });
}

describe("a failed action's call log", () => {
  it('names the check and the element in the way, once, with no body and no label', () => {
    const tail = callLogTail(hoverTimeout());
    expect(tail.at(-1)).toBe(
      '- <button class="pointer-events-auto shadow-popover inline-flex items-center gap-1 rounded-md">…</button> intercepts pointer events',
    );
    expect(tail).toContain('- element is visible and stable');
    expect(tail.filter((line) => line.includes('intercepts'))).toHaveLength(1);
    expect(tail.some((line) => /retrying|waiting \d+ms|scrolling/.test(line))).toBe(false);
    const all = tail.join('\n');
    for (const secret of ['Toplantı', 'Ada', 'yeni mesaj', 'aria-label'])
      expect(all).not.toContain(secret);
  });

  it('is read from the message when the error has no log of its own', () => {
    const fromMessage = new Error(hoverTimeout().message);
    expect(callLogTail(fromMessage)).toEqual(callLogTail(hoverTimeout()));
  });

  it('reaches the short error line too (the dimming hid it all week)', () => {
    const line = shortError(hoverTimeout());
    expect(line).toContain('- waiting for');
    expect(line).toContain('intercepts pointer events');
    expect(line).not.toContain('Toplantı');
  });

  it("keeps no person's or conversation's name from a locator, and the app's own words", () => {
    const error = new Error(
      [
        'locator.click: Timeout 30000ms exceeded.',
        'Call log:',
        `${DIM}  - waiting for getByRole('listbox', { name: 'Kişiler' }).getByRole('option', { name: 'Ada Yılmaz' })${UNDIM}`,
        `${DIM}  - waiting for locator('internal:role=link[name="Ada Yılmaz"i]')${UNDIM}`,
        `${DIM}  - waiting for getByRole('button', { name: 'Diğer işlemler' })${UNDIM}`,
      ].join('\n'),
    );
    const all = [shortError(error), ...callLogTail(error)].join('\n');
    expect(all).not.toContain('Ada');
    expect(all).toContain("getByRole('listbox', { name: 'Kişiler' })");
    expect(all).toContain("getByRole('button', { name: 'Diğer işlemler' })");
  });

  it('says which of several waits stopped, the call log kept', () => {
    const named = namedStep('the thread pane did not open', hoverTimeout());
    expect(shortError(named).startsWith('the thread pane did not open: locator.hover')).toBe(true);
    expect(callLogTail(named)).toEqual(callLogTail(hoverTimeout()));
  });
});
