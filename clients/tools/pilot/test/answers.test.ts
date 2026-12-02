// The seat's answers after the fourth agent session (2026-12-02, P20 (ha) (7)): a step that ran out
// of time says what stood in the way and what to do, from the library's call log, without copying
// a word of it (the log quotes elements and locators with their text); `thread` names its steps;
// a message not drawn may be a reply that lives only in its thread.
import { describe, expect, it } from 'vitest';
import { THREAD_STEPS, notDrawnAnswer, timeoutAnswer, timeoutKind } from '../src/answers.ts';

/** A message body and a person's name, as a call log quotes them. */
const BODY = 'Körfez Market 4633 sevkiyat planı';
const NAME = 'Nil Pilotoğlu';

function callLog(...tail: string[]): string {
  return [
    'locator.click: Timeout 20000ms exceeded.',
    'Call log:',
    `  - waiting for locator('article').filter({ hasText: '${BODY}' }).getByRole('button', { name: /yanıt|reply/i }).first()`,
    `    - locator resolved to <button type="button" aria-label="3 yanıt, son yanıt ${NAME}">3 yanıt</button>`,
    '  - attempting click action',
    '    2 × waiting for element to be visible, enabled and stable',
    '      - element is visible, enabled and stable',
    '      - scrolling into view if needed',
    '      - done scrolling',
    ...tail,
  ].join('\n');
}

const COVERED = callLog(
  `      - <p class="break-words">${BODY}</p> intercepts pointer events`,
  '    - retrying click action',
  '      - waiting 20ms',
  '      - element is visible, enabled and stable',
  '      - done scrolling',
  '      - <svg aria-hidden="true" class="size-4">…</svg> from <button type="button" class="pointer-events-auto shadow-popover">…</button> subtree intercepts pointer events',
  '    - retrying click action',
  '      - waiting 500ms',
);

const MOVING = callLog(
  `      - <svg aria-hidden="true"></svg> from <div aria-label="${NAME}">…</div> subtree intercepts pointer events`,
  '    - retrying click action',
  '      - waiting for element to be visible, enabled and stable',
  '      - element is not stable',
  '    - retrying click action',
  '      - waiting 500ms',
);

const WAITED = [
  'locator.waitFor: Timeout 20000ms exceeded.',
  'Call log:',
  "  - waiting for getByRole('complementary', { name: 'Yanıt dizisi' }) to be visible",
].join('\n');

describe('a step that ran out of time', () => {
  it("is read by the call log's last word on the target", () => {
    expect(timeoutKind(COVERED)).toBe('covered');
    expect(timeoutKind(MOVING)).toBe('moving');
    expect(timeoutKind(WAITED)).toBe('waited');
    expect(timeoutKind(callLog('      - element is outside of the viewport'))).toBe('unseen');
  });

  it('names the newest-messages button when it lay over the target, and says what to do', () => {
    const answer = timeoutAnswer(COVERED, '3 yeni mesaj');
    expect(answer).toContain('"3 yeni mesaj"');
    expect(answer).toContain("the timeline's button for the newest messages");
    expect(answer).toContain('scroll down once');
    expect(answer).toContain('click "3 yeni mesaj"');
    expect(answer).toContain('within 20 s');
    // Something else over it (the button is not shown): no button is named.
    const other = timeoutAnswer(COVERED, null);
    expect(other).toContain('press Escape');
    expect(other).not.toContain('newest');
  });

  it('does not blame the newest-messages button when something else took the click', () => {
    // An open menu over the target while the conversation is scrolled away (the button is shown).
    const menu = callLog(
      `      - <div role="menuitem" tabindex="-1" class="flex rounded-sm">${BODY}</div> intercepts pointer events`,
      '    - retrying click action',
      '      - waiting 500ms',
    );
    expect(timeoutKind(menu)).toBe('covered');
    const answer = timeoutAnswer(menu, '3 yeni mesaj');
    expect(answer).toContain('press Escape');
    expect(answer).not.toContain("the timeline's button for the newest messages");
    expect(answer).not.toContain('scroll down');
    expect(answer).not.toContain('4633');
  });

  it('says to run the command again when the target kept moving', () => {
    expect(timeoutAnswer(MOVING, '3 yeni mesaj')).toContain('kept moving');
    expect(timeoutAnswer(MOVING, null)).toContain('run the command again');
  });

  it('copies no message text and no name from the call log', () => {
    for (const log of [COVERED, MOVING, WAITED, callLog('      - element is not visible')])
      for (const newest of ['3 yeni mesaj', null]) {
        const answer = timeoutAnswer(log, newest);
        expect(answer).not.toContain('4633');
        expect(answer).not.toContain('Körfez');
        expect(answer).not.toContain('Pilotoğlu');
        expect(answer).not.toMatch(/<|locator|getByRole|aria-label/);
      }
  });
});

describe('thread', () => {
  it('names its click and its wait apart, so an answer says which one failed', () => {
    expect(THREAD_STEPS.click).toContain('reply count');
    expect(THREAD_STEPS.pane).toContain('thread pane');
    expect(new Set(Object.values(THREAD_STEPS)).size).toBe(3);
  });
});

describe('a message that is not drawn', () => {
  it('may be a reply, which is drawn only in its thread: the answer says to open it', () => {
    const answer = notDrawnAnswer('Rampa 2', null);
    expect(answer).toContain('drawn only in its thread');
    expect(answer).toContain('thread <part of its first message>');
    expect(answer).not.toContain('scrolled away');
    expect(notDrawnAnswer('Rampa 2', 'Yeni mesajlar var')).toContain('click "Yeni mesajlar var"');
  });
});
