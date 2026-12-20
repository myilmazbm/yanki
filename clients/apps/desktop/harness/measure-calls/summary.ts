// The summary of a recorded run again, from its raw files alone (a reader's check of the record):
//   node harness/measure-calls/summary.ts <folder with cycles.jsonl and machine.json>
import '../ts-resolve.ts';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { CycleRecord } from './calls.ts';
import type { MachineSample } from './machine.ts';

const { summarise } = await import('./calls.ts');

const folder = process.argv[2];
if (folder === undefined) throw new Error('usage: summary.ts <folder>');
const records = readFileSync(join(folder, 'cycles.jsonl'), 'utf8')
  .split(/\r?\n/)
  .filter((l) => l.trim() !== '')
  .map((l) => JSON.parse(l) as CycleRecord & { error?: string })
  .filter((r) => r.error === undefined);
const samples = JSON.parse(readFileSync(join(folder, 'machine.json'), 'utf8')) as MachineSample[];
console.info(JSON.stringify(summarise(records, samples), null, 2));
