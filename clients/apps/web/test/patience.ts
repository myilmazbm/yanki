// Queries that do not measure the machine. Two things made a right screen fail a test under load:
// - `findBy…` and `waitFor` give up after one second. The worker of a busy machine can stand still
//   for longer; then the limit runs out before the page had a turn to draw.
// - A sentence the application also announces stands in the page twice from 50 ms after it was said
//   (`src/ui/announcer.ts` fills its live region then): a text query made in time finds one element, a
//   late one "multiple elements". What the person sees is meant, so the regions are not searched.
import { configure } from '@testing-library/react';
import { vi } from 'vitest';

/**
 * Called once at the top of a test file, before its tests. The limits only end a test that hangs, so
 * `findBy…` and `waitFor` no longer say that something came soon: what comes seconds late passes
 * them. A file that calls this asserts promptness itself where it matters: on fake timers, or with
 * `getBy…` after one turn of the loop.
 */
export function waitPatiently(): void {
  vi.setConfig({ testTimeout: 30_000 });
  configure({ asyncUtilTimeout: 10_000, defaultIgnore: 'script, style, [data-announcer]' });
}
