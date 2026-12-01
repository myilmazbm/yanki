import { useSyncExternalStore } from 'react';
import type { Formatters } from '@yanki/i18n';

/**
 * The start of the local day, for the list's times ("14:05" today, the weekday this week, a date
 * before). One timer for the whole list fires at local midnight; rows re-render only then.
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

const WEEK_DAYS = 6;

/**
 * The list's time of a last message: the time today, `yesterday` (the timeline's day separator
 * says the same) the day before, the weekday within a week, else the date.
 */
export function listTime(
  at: number,
  today: number,
  format: Formatters,
  yesterday: string,
): string {
  if (at >= today) return format.time(at);
  const dayBefore = new Date(today);
  dayBefore.setDate(dayBefore.getDate() - 1);
  if (at >= dayBefore.getTime()) return yesterday;
  const weekAgo = new Date(today);
  weekAgo.setDate(weekAgo.getDate() - WEEK_DAYS);
  if (at >= weekAgo.getTime()) return format.date(at, 'weekday');
  return format.date(at, 'short');
}
