// The list's time of a last message says "yesterday" like the timeline's day separator does.
import { createFormatters } from '@yanki/i18n';
import { expect, test } from 'vitest';
import { listTime } from '../../src/features/sidebar/day.ts';

test('yesterday is a word, older days of the week the weekday', () => {
  const format = createFormatters('tr');
  const today = new Date(2026, 10, 30).getTime();
  const at = (day: number, hour: number) => new Date(2026, 10, day, hour).getTime();
  expect(listTime(at(29, 23), today, format, 'Dün')).toBe('Dün');
  expect(listTime(at(29, 0), today, format, 'Dün')).toBe('Dün');
  expect(listTime(at(28, 23), today, format, 'Dün')).toBe(format.date(at(28, 23), 'weekday'));
});
