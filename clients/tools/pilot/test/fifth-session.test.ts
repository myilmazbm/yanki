// The rig's answers after the fifth agent session (P20 (hc) (4)): `look` says how many rows the
// chat list holds besides those it draws, `click` tells equal controls apart by where they sit,
// and a load's answer reads the heading once it stops changing, a few seconds at most.
import { describe, expect, it } from 'vitest';
import { sayCandidate, twoPlacesNote } from '../src/answers.ts';
import type { Candidate } from '../src/answers.ts';
import { afterList, chatListNote, undrawnRows } from '../src/screen.ts';
import type { ListFacts } from '../src/screen.ts';
import { bareTitleNote, settledText } from '../src/settle.ts';

describe("the chat list's undrawn rows", () => {
  // As measured on the live list (2026-12-02): drawn rows 56.3 px apart, 13 drawn; the virtual list
  // pads 56 px for an undrawn row it has measured and up to 58 px for one it has not yet drawn.
  const box = (abovePx: number, belowPx: number): ListFacts => ({
    drawn: 13,
    positions: [],
    scrolls: true,
    abovePx,
    belowPx,
    pitch: 56.3,
  });

  it('are counted from the scroll box at the top, in the middle and at the end', () => {
    const guess = (above: number, below: number, aboveUpTo = above, belowUpTo = below) => ({
      above,
      below,
      exact: false,
      aboveUpTo,
      belowUpTo,
    });
    expect(undrawnRows(box(0, 13 * 58))).toEqual(guess(0, 13));
    expect(undrawnRows(box(8 * 56, 4 * 58))).toEqual(guess(8, 4));
    expect(undrawnRows(box(13 * 56, 0))).toEqual(guess(13, 0));
    // A longer list: the box cannot tell a row never drawn (58 px) from one drawn before (56 px),
    // so the count is a range that holds the true one either way.
    expect(undrawnRows(box(0, 30 * 58))).toEqual(guess(0, 30, 0, 31));
    expect(undrawnRows(box(0, 30 * 56))).toEqual(guess(0, 29, 0, 30));
    expect(chatListNote(guess(0, 30, 0, 31))).toContain('about 30 to 31 more below are');
    // A list that does not scroll draws every row.
    expect(undrawnRows({ ...box(0, 0), scrolls: false })).toEqual({
      above: 0,
      below: 0,
      exact: true,
    });
  });

  it("are counted exactly from the rows' own position when every drawn row carries it", () => {
    const rows = (from: number, to: number, size: number) =>
      Array.from({ length: to - from + 1 }, (_, index) => ({ pos: from + index, size }));
    const at = (from: number, to: number) => ({
      ...box(999, 999),
      drawn: to - from + 1,
      positions: rows(from, to, 22),
    });
    expect(undrawnRows(at(1, 13))).toEqual({ above: 0, below: 9, exact: true });
    expect(undrawnRows(at(5, 17))).toEqual({ above: 4, below: 5, exact: true });
    expect(undrawnRows(at(10, 22))).toEqual({ above: 9, below: 0, exact: true });
    // A row drawn without its position: the scroll box counts instead.
    expect(undrawnRows({ ...at(1, 13), drawn: 14 })?.exact).toBe(false);
  });

  it('give one line that says how to reach them, and none when every row is drawn', () => {
    expect(chatListNote({ above: 0, below: 0, exact: true })).toBe(null);
    expect(chatListNote(null)).toBe(null);
    const both = chatListNote({ above: 2, below: 9, exact: false }) ?? '';
    expect(both).toContain('about 9 more below and about 2 above are in the list and not drawn');
    expect(both).toContain('scroll down chats');
    expect(both).toContain('scroll up chats');
    expect(both).toContain('open <title>');
    const one = chatListNote({ above: 0, below: 1, exact: true }) ?? '';
    expect(one).toContain('1 more below is in the list');
    expect(one).not.toContain('scroll up');
  });

  it("is said right after the list, at the list's depth", () => {
    const tree = [
      '- region "Sohbetler":',
      '  - heading "Sohbet" [level=1]',
      '  - list "Sohbetler":',
      '    - listitem:',
      '      - link "Genel"',
      '- main:',
      '  - heading "Genel" [level=1]',
    ].join('\n');
    const lines = afterList(tree, ['Sohbetler'], 'N').split('\n');
    expect(lines[5]).toBe('  - (N)');
    expect(lines[6]).toBe('- main:');
    // A cut screen that left the list out: the line comes last.
    expect(afterList('- main:', ['Sohbetler'], 'N')).toBe('- main:\n- (N)');
  });
});

describe('equal controls in two places', () => {
  const tree: Candidate = {
    role: 'button',
    name: 'depo kanalının ayrıntıları',
    context: 'Lojistik O5 kanalları',
    landmarks: ['region "Takımlar ve kanallar"'],
    href: '',
  };
  const page: Candidate = { ...tree, landmarks: ['main', 'region "Kanallar"'] };

  it('are told apart by the region each one sits in', () => {
    expect(sayCandidate(tree, true)).toBe(
      'button "depo kanalının ayrıntıları" in "Lojistik O5 kanalları", inside region "Takımlar ve kanallar"',
    );
    expect(sayCandidate(page, true)).toContain('inside main › region "Kanallar"');
    // A name that matched one thing is said as before.
    expect(sayCandidate(page, false)).not.toContain('inside');
    expect(twoPlacesNote([tree, page])).toContain('the same control offered in two places');
    expect(twoPlacesNote([tree, { ...page, name: 'Genel kanalının ayrıntıları' }])).toBe('');
  });
});

describe('a heading read after a load', () => {
  /** A clock that moves only when the wait sleeps or a read takes time. */
  function clock(texts: (at: number) => string, readMs = 0) {
    let time = 0;
    return {
      read: () => {
        time += readMs;
        return Promise.resolve(texts(time));
      },
      sleep: (ms: number) => {
        time += ms;
        return Promise.resolve();
      },
      now: () => time,
    };
  }
  const options = { quietMs: 1_000, limitMs: 4_000, stepMs: 250 };

  it('is the name with its team once the team list arrives', async () => {
    const c = clock((at) => (at < 700 ? 'sevkiyat' : 'sevkiyat · Lojistik O5'));
    expect(await settledText(c.read, options, c.sleep, c.now)).toEqual({
      text: 'sevkiyat · Lojistik O5',
      settled: true,
    });
    expect(c.now()).toBeLessThan(2_000);
  });

  it('is answered as it last read, unsettled, when it keeps changing past the limit', async () => {
    const c = clock((at) => (Math.floor(at / 500) % 2 === 0 ? 'a' : 'b'), 100);
    const got = await settledText(c.read, options, c.sleep, c.now);
    expect(got.settled).toBe(false);
    // Bounded: the limit and at most one more step and read.
    expect(c.now()).toBeLessThanOrEqual(4_000 + 250 + 100);
  });

  it('that settled without a team says a channel may still gain it', () => {
    // The team list answered after the quiet time: the bare name held and counted as settled.
    expect(bareTitleNote('sevkiyat', 'chat/0193-a')).toContain('gains its team');
    expect(bareTitleNote('sevkiyat · Lojistik O5', 'chat/0193-a')).toBe('');
    expect(bareTitleNote('Lojistik O5', 'teams/0193-b')).toBe('');
    expect(bareTitleNote('', 'chat/0193-a')).toBe('');
  });
});
