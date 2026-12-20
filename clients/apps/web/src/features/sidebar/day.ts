import type { Formatters } from '@yanki/i18n';

const WEEK_DAYS = 6;

/**
 * The list's time of a last message: the time today, `yesterday` (the timeline's day separator
 * says the same) the day before, the weekday within a week, else the date.
 */
export function listTime(at: number, today: number, format: Formatters, yesterday: string): string {
  if (at >= today) return format.time(at);
  const dayBefore = new Date(today);
  dayBefore.setDate(dayBefore.getDate() - 1);
  if (at >= dayBefore.getTime()) return yesterday;
  const weekAgo = new Date(today);
  weekAgo.setDate(weekAgo.getDate() - WEEK_DAYS);
  if (at >= weekAgo.getTime()) return format.date(at, 'weekday');
  return format.date(at, 'short');
}
