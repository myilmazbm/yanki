// Windows' reserved ports read from netsh in the languages it prints, the kept port chosen
// outside them, and a row's text without a path of the machine.
import { describe, expect, it } from 'vitest';
import { judgeDay, tableOf, withoutMachinePaths } from '../src/evidence.ts';
import type { JournalEvent } from '../src/journal.ts';
import {
  choosePortFrom,
  parseDynamicRange,
  parseExcludedRanges,
  rangeHolding,
  reservedSentence,
} from '../src/ports.ts';

// As this machine printed it on 2026-12-09 (Windows 11, display language Turkish: these lines
// have only an English resource here).
const ENGLISH = `
Protocol tcp Port Exclusion Ranges

Start Port    End Port
----------    --------
      2869        2869
     49669       49768
     50000       50059     *
     50516       50615

* - Administered port exclusions.
`;

// A system whose resource for these lines is Turkish; read through the OEM code page as UTF-8 the
// letters outside ASCII arrive broken, the numbers do not.
const TURKISH = `
Protokol tcp Ba\uFFFDlant\uFFFD Noktas\uFFFD D\uFFFDlama Aral\uFFFDklar\uFFFD

Ba\uFFFDlang\uFFFD\uFFFD Ba\uFFFDlant\uFFFD Noktas\uFFFD    Biti\uFFFD Ba\uFFFDlant\uFFFD Noktas\uFFFD
--------------------------    ----------------------
      2869        2869
     49669       49768
     50000       50059     *
     50516       50615

* - Y\u00F6netilen ba\u011Flant\u0131 noktas\u0131 d\u0131\u015Flamalar\u0131.
`;

const DYNAMIC_ENGLISH = `
Protocol tcp Dynamic Port Range
---------------------------------
Start Port      : 49152
Number of Ports : 16384
`;

const DYNAMIC_TURKISH = `
Protokol tcp Dinamik Ba\u011Flant\u0131 Noktas\u0131 Aral\u0131\u011F\u0131
---------------------------------
Ba\u015Flang\u0131\u00E7 Ba\u011Flant\u0131 Noktas\u0131      : 49152
Ba\u011Flant\u0131 Noktas\u0131 Say\u0131s\u0131 : 16384
`;

describe('reserved ranges', () => {
  it('reads the same ranges in English and in Turkish', () => {
    const expected = [
      { start: 2869, end: 2869, administered: false },
      { start: 49669, end: 49768, administered: false },
      { start: 50000, end: 50059, administered: true },
      { start: 50516, end: 50615, administered: false },
    ];
    expect(parseExcludedRanges(ENGLISH)).toEqual(expected);
    expect(parseExcludedRanges(TURKISH)).toEqual(expected);
    expect(parseDynamicRange(DYNAMIC_ENGLISH)).toEqual({ start: 49152, end: 65535 });
    expect(parseDynamicRange(DYNAMIC_TURKISH)).toEqual({ start: 49152, end: 65535 });
  });

  it('names the week port and says what it means', () => {
    const range = rangeHolding(50585, parseExcludedRanges(ENGLISH));
    expect(range).toEqual({ start: 50516, end: 50615, administered: false });
    if (range === undefined) return;
    const sentence = reservedSentence("pilot's node", 50585, range);
    expect(sentence).toContain('50585');
    expect(sentence).toContain('50516-50615');
    expect(sentence).toContain('next restart');
    expect(sentence).toContain('report --day');
    expect(rangeHolding(50060, parseExcludedRanges(ENGLISH))).toBeUndefined();
  });

  it('chooses a kept port below the dynamic range and outside every exclusion', async () => {
    const excluded = [{ start: 20000, end: 48000, administered: false }];
    const tried: number[] = [];
    let draw = 0;
    const draws = [0, 0.99, 0.999];
    const choice = await choosePortFrom(
      { start: 49152, end: 65535 },
      excluded,
      (port) => {
        tried.push(port);
        return Promise.resolve(tried.length > 1);
      },
      () => draws[draw++ % draws.length] ?? 0,
    );
    // 20000 is excluded (never probed), the first free one would not bind, the next does.
    expect(tried.every((port) => port > 48000 && port < 49152)).toBe(true);
    expect(choice.port).toBe(tried.at(-1));
    expect(choice.why).toContain('49152-65535');
  });
});

describe('a row without a machine path', () => {
  const work = 'C:\\Users\\someone\\AppData\\Local\\Temp\\ywt\\pilot-run';
  const events: JournalEvent[] = [
    { at: '2026-12-09T07:44:10Z', kind: 'supervisor-lost', lastAlive: '2026-12-09T02:02:40Z' },
    { at: '2026-12-09T07:44:20Z', kind: 'supervisor-start', build: 'b1' },
    {
      at: '2026-12-09T07:44:40Z',
      kind: 'problem',
      message: `Error: yanki.exe exited with 1; see ${work}\\node\\logs`,
    },
    {
      at: '2026-12-09T07:46:00Z',
      kind: 'problem',
      message: 'Error: could not open D:\\elsewhere\\file.txt or \\\\host\\share\\x',
    },
  ];

  it('writes a work-folder path relative to it and leaves any other path out', () => {
    expect(withoutMachinePaths(`see ${work.toLowerCase()}/node/logs`, work)).toBe(
      'see {work}/node/logs',
    );
    // A LocalDB error names the server after the machine.
    expect(
      withoutMachinePaths('Msg 5833, Server hostx\\LOCALDB#C701E301, Line 1', undefined, ['HOSTX']),
    ).toBe('Msg 5833, Server {machine}\\LOCALDB#C701E301, Line 1');
    const row = judgeDay({
      day: '2026-12-09',
      readAt: '2026-12-10T08:00:00Z',
      final: true,
      people: [],
      events,
      report: { enabled: true, rows: [] },
      work,
    });
    const text = tableOf([{ ...row, readBy: 'report' }]);
    expect(text).toContain('see {work}\\node\\logs');
    expect(text).toContain('could not open {a path} or {a path}');
    expect(text).not.toMatch(/[A-Za-z]:\\|someone/);
    expect(text).toContain('koşu bittikten sonra `report` ile okundu');
  });
});
