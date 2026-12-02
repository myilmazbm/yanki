// The same announcement twice in a row must reach the live region twice (it is emptied first);
// the polite region does not keep an old message for good (P20 (gc)).
import { afterEach, expect, test, vi } from 'vitest';
import { announce, CLEAR_DELAY_MS, mountAnnouncer } from '../../src/ui/announcer.ts';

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
  vi.advanceTimersByTime(50);
  expect(polite?.textContent).toBe('3 yeni mesaj');
  announce('3 yeni mesaj');
  expect(polite?.textContent).toBe('');
  vi.advanceTimersByTime(50);
  expect(polite?.textContent).toBe('3 yeni mesaj');
});

test('the polite region empties itself, and an older timer never empties a newer message', () => {
  vi.useFakeTimers();
  mountAnnouncer();
  const polite = document.querySelector('[data-announcer="polite"]');
  const assertive = document.querySelector('[data-announcer="assertive"]');
  announce('Mesaj silindi.');
  vi.advanceTimersByTime(50);
  // A newer message just before the older one's clear time: it stays its own full delay.
  vi.advanceTimersByTime(CLEAR_DELAY_MS - 100);
  announce('Kaydedildi.');
  vi.advanceTimersByTime(50 + 100);
  expect(polite?.textContent).toBe('Kaydedildi.');
  vi.advanceTimersByTime(CLEAR_DELAY_MS - 150);
  expect(polite?.textContent).toBe('Kaydedildi.');
  vi.advanceTimersByTime(100);
  expect(polite?.textContent).toBe('');
  // The assertive region keeps its message (what the user must hear stays until the next one).
  announce('Bağlantı koptu.', 'assertive');
  vi.advanceTimersByTime(50 + CLEAR_DELAY_MS);
  expect(assertive?.textContent).toBe('Bağlantı koptu.');
});
