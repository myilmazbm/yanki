// After a failed flow, every page still open says what the browser holds of the one-active-tab
// lock (T13, `src/data/activeTab.ts`): held and pending requests with their client ids, how the
// page was loaded, and whether it shows the take-over screen. Lock names, modes and client ids
// only; nothing of a person. It never fails a flow and never hides the flow's own error.
import type { BrowserContext, TestInfo } from '@playwright/test';
import { product, texts } from './text.ts';

const LOCK = 'yanki.active-tab';
const TITLES = [
  texts('tr').shell('otherTabTitle', product),
  texts('en').shell('otherTabTitle', product),
];

/** Writes one `[e2e] tab lock` line per open page of `contexts` when the flow did not pass. */
export async function reportTabLocks(
  testInfo: TestInfo,
  contexts: readonly BrowserContext[],
): Promise<void> {
  if (testInfo.status === testInfo.expectedStatus) return;
  let index = 0;
  for (const context of contexts) {
    let pages;
    try {
      pages = context.pages();
    } catch {
      continue;
    }
    for (const page of pages) {
      index += 1;
      if (page.isClosed()) continue;
      const read = page.evaluate(
        async ([lock, titles]) => {
          const query = await navigator.locks.query();
          const ours = (list: readonly LockInfo[] | undefined) =>
            (list ?? [])
              .filter((info) => info.name === lock)
              .map((info) => ({ mode: info.mode, clientId: info.clientId }));
          const navigation = performance.getEntriesByType('navigation')[0] as
            PerformanceNavigationTiming | undefined;
          const heading = document.querySelector('h1')?.textContent.trim() ?? '';
          return {
            navigation: navigation?.type ?? 'unknown',
            screen: titles.includes(heading),
            held: ours(query.held),
            pending: ours(query.pending),
          };
        },
        [LOCK, TITLES] as const,
      );
      read.catch(() => undefined);
      let stop: ReturnType<typeof setTimeout> | undefined;
      const timeout = new Promise<string>((resolve) => {
        stop = setTimeout(() => {
          resolve('no answer in 3 s');
        }, 3_000);
      });
      const line = await Promise.race([read.then((value) => JSON.stringify(value)), timeout])
        .catch((error: unknown) => `not readable: ${String(error).split('\n')[0] ?? ''}`)
        .finally(() => {
          clearTimeout(stop);
        });
      const text = `page ${String(index)}: ${line}`;
      console.info(`[e2e] tab lock after the failure: ${text}`);
      await testInfo
        .attach(`tab lock, page ${String(index)}`, { body: text, contentType: 'text/plain' })
        .catch(() => undefined);
    }
  }
}
