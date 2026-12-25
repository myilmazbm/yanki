// Limits that do not measure the machine: `findBy…` and `waitFor` give up after one second. The
// worker of a busy machine can stand still for longer; then the limit runs out before the page had a
// turn to draw, and a right screen fails its test.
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
  configure({ asyncUtilTimeout: 10_000 });
}
