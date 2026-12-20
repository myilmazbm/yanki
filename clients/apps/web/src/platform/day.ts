import { useSyncExternalStore } from 'react';

/**
 * The start of the local day, for what names a day relative to today: the conversation list's
 * times ("14:05" today, the weekday this week, a date before) and the timeline's day separators
 * ("today", "yesterday"). One timer for the page fires at local midnight; readers re-render only
 * then. Read through `useDayStart`, never the clock in render: the React Compiler keeps such a
 * read's first answer.
 */
const listeners = new Set<() => void>();
let dayStart = startOfDay(Date.now());
let timer: ReturnType<typeof setTimeout> | undefined;

function startOfDay(ms: number): number {
  const date = new Date(ms);
  date.setHours(0, 0, 0, 0);
  return date.getTime();
}

function arm(): void {
  const next = new Date(dayStart);
  next.setDate(next.getDate() + 1);
  // A little past midnight: a timer that fires early would keep yesterday.
  timer = setTimeout(
    () => {
      timer = undefined;
      dayStart = startOfDay(Date.now());
      for (const listener of [...listeners]) listener();
      if (listeners.size > 0) arm();
    },
    Math.max(1_000, next.getTime() - Date.now() + 1_000),
  );
}

function subscribe(listener: () => void): () => void {
  dayStart = startOfDay(Date.now());
  listeners.add(listener);
  if (timer === undefined) arm();
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0 && timer !== undefined) {
      clearTimeout(timer);
      timer = undefined;
    }
  };
}

function getDayStart(): number {
  return dayStart;
}

export function useDayStart(): number {
  return useSyncExternalStore(subscribe, getDayStart);
}
