// The same announcement twice in a row must reach the live region twice (it is emptied first);
// neither region keeps an old message for good (P20 (gc)): it is not read again later, and it is
// not found as page text once the moment has passed.
import { screen } from '@testing-library/react';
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

test('both regions empty themselves, and an older timer never empties a newer message', () => {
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
  // The assertive region too: placed (and so spoken) at once, kept while a reader speaks it, then
  // emptied; an announcement of the other region does not touch its timer.
  announce('Bağlantı koptu.', 'assertive');
  vi.advanceTimersByTime(50);
  expect(assertive?.textContent).toBe('Bağlantı koptu.');
  announce('Kaydedildi.');
  vi.advanceTimersByTime(CLEAR_DELAY_MS - 1);
  expect(assertive?.textContent).toBe('Bağlantı koptu.');
  vi.advanceTimersByTime(1);
  expect(assertive?.textContent).toBe('');
});

test('a text query of the web tests passes over the regions (test/setup.ts)', () => {
  vi.useFakeTimers();
  announce('Kaydedildi.');
  vi.advanceTimersByTime(50);
  expect(document.querySelector('[data-announcer="polite"]')?.textContent).toBe('Kaydedildi.');
  expect(screen.queryByText('Kaydedildi.')).toBeNull();
});
