// The same announcement twice in a row must reach the live region twice (it is emptied first).
import { afterEach, expect, test, vi } from 'vitest';
import { announce, mountAnnouncer } from '../../src/ui/announcer.ts';

afterEach(() => {
  vi.useRealTimers();
});

test('repeated text is re-announced and regions exist before the first message', () => {
  vi.useFakeTimers();
  mountAnnouncer();
  const polite = document.querySelector('[data-announcer="polite"]');
  expect(polite?.getAttribute('aria-live')).toBe('polite');
  expect(document.querySelector('[data-announcer="assertive"]')?.getAttribute('aria-live')).toBe(
    'assertive',
  );
  announce('3 yeni mesaj');
  vi.runAllTimers();
  expect(polite?.textContent).toBe('3 yeni mesaj');
  announce('3 yeni mesaj');
  expect(polite?.textContent).toBe('');
  vi.runAllTimers();
  expect(polite?.textContent).toBe('3 yeni mesaj');
});
