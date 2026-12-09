// Windows' reserved ports read from netsh in the languages it prints, the kept port chosen
// outside them, and a row's text without a path of the machine.
import { existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { judgeDay, machineNames, tableOf, withoutMachinePaths } from '../src/evidence.ts';
import type { DayRow } from '../src/evidence.ts';
import type { JournalEvent } from '../src/journal.ts';
import { paths } from '../src/layout.ts';
import {
  choosePortFrom,
  parseDynamicRange,
  parseExcludedRanges,
  rangeHolding,
  refuseReservedNodePort,
  reservedSentence,
} from '../src/ports.ts';
import { keepReading } from '../src/reading.ts';
import { readDays } from '../src/record.ts';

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

describe('a path or a name of the machine in a row', () => {
  it('leaves out a path under the user folder whole, also where a folder name holds a space', () => {
    const homes = [
      String.raw`C:\Users\Example Person\AppData\Local`,
      String.raw`C:\Users\Example Person`,
    ];
    expect(
      withoutMachinePaths(
        String.raw`could not open c:\users\example person\Documents\Old Files\x.txt: denied`,
        undefined,
        [],
        homes,
      ),
    ).toBe('could not open {a path}: denied');
    expect(
      withoutMachinePaths(String.raw`see C:\Program Files\Yanki\logs now`, undefined, [], []),
    ).toBe('see {a path} now');
  });

  it('keeps the tool own words when the machine or the account has such a generic name', () => {
    const saved = { ...process.env };
    try {
      process.env.USERNAME = 'admin';
      process.env.USERDOMAIN = 'Seat';
      expect(machineNames()).not.toContain('admin');
      expect(machineNames()).not.toContain('seat');
    } finally {
      process.env = saved;
    }
  });
});

describe('a reading the ranges cannot be made for', () => {
  it('says so and lets the command go on; a range that holds the port refuses', async () => {
    const said: string[] = [];
    await refuseReservedNodePort(
      50585,
      (line) => said.push(line),
      () => Promise.reject(new Error('netsh timed out')),
    );
    expect(said.join('\n')).toContain('the node port is not checked');
    await expect(
      refuseReservedNodePort(
        50585,
        () => undefined,
        () => Promise.resolve([{ start: 50516, end: 50615, administered: false }]),
      ),
    ).rejects.toThrow(/50585 lies inside 50516-50615/);
  });
});

describe('a row report reads itself keeps the supervisor rules', () => {
  const day = '2026-12-09';
  const end = Date.parse('2026-12-10T00:00:00Z');
  const failed = (readAt: string): DayRow => ({
    ...judgeDay({
      day,
      readAt,
      final: true,
      people: [],
      events: [],
      report: { enabled: true, rows: [] },
    }),
    verdict: 'failed',
    reasons: ['load-000001 completed no audit'],
  });

  it('is provisional until 01:30Z, waits once when it fails, then is recorded as reread', () => {
    const work = mkdtempSync(join(tmpdir(), 'pilot-keep-'));
    try {
      const p = paths(work);
      mkdirSync(p.evidence, { recursive: true });
      const aside = join(work, 'aside');
      const said: string[] = [];
      const say = (line: string) => said.push(line);
      const rawFile = (stamp: string) => {
        mkdirSync(join(aside, day), { recursive: true });
        writeFileSync(join(aside, day, `${stamp}.json`), '{}');
      };

      rawFile('a');
      keepReading(p, day, failed('2026-12-10T01:00:00Z'), aside, say, end + 60 * 60_000);
      expect(said.at(-1)).toContain('provisional and not recorded');
      expect(readDays(p)).toEqual([]);
      expect(existsSync(p.raw)).toBe(false);

      rmSync(aside, { recursive: true });
      rawFile('b');
      keepReading(p, day, failed('2026-12-10T02:00:00Z'), aside, say, end + 2 * 3600_000);
      expect(said.at(-1)).toContain(`first-reading-${day}.json`);
      expect(readDays(p)).toEqual([]);
      expect(readdirSync(join(p.raw, day))).toEqual(['b.json']);

      rmSync(aside, { recursive: true });
      rawFile('c');
      keepReading(p, day, failed('2026-12-10T03:00:00Z'), aside, say, end + 3 * 3600_000);
      expect(said.at(-1)).toContain('provisional and not recorded');
      expect(readDays(p)).toEqual([]);

      keepReading(p, day, failed('2026-12-10T07:00:00Z'), aside, say, end + 7 * 3600_000);
      const [row] = readDays(p);
      expect(row?.readBy).toBe('report');
      expect(row?.reread?.firstReadAt).toBe('2026-12-10T02:00:00Z');
      expect(existsSync(join(p.evidence, `first-reading-${day}.json`))).toBe(false);
      expect(readdirSync(join(p.raw, day)).sort()).toEqual(['b.json', 'c.json']);

      keepReading(p, day, failed('2026-12-10T08:00:00Z'), aside, say, end + 8 * 3600_000);
      expect(said.at(-1)).toContain('recorded meanwhile');
      expect(readDays(p)).toHaveLength(1);
    } finally {
      rmSync(work, { recursive: true, force: true });
    }
  });
});
