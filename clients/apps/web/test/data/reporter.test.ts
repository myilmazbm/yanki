import type { ClientErrorReport } from '@yanki/core';
import { expect, test } from 'vitest';
import { ErrorReporter, watchErrors } from '../../src/data/reporter.ts';

function reporter() {
  const sent: ClientErrorReport[] = [];
  let now = 1_000_000;
  const instance = new ErrorReporter({
    platform: 'web',
    send: (report) => {
      sent.push(report);
      return Promise.resolve();
    },
    appVersion: '1.2.3',
    origin: 'https://yanki.corp.example',
    now: () => now,
  });
  return {
    instance,
    sent,
    advance: (ms: number) => {
      now += ms;
    },
  };
}

test('a report carries the error, not what the user wrote', () => {
  const { instance, sent } = reporter();
  const error = new SyntaxError(
    `Unexpected token 'h', "hello Ayşe, the code is 4711" is not valid JSON (from ayse@corp.example)`,
  );
  error.stack = [
    'SyntaxError: Unexpected token, "hello Ayşe, the code is 4711"',
    '    at parse (https://yanki.corp.example/assets/index-abc.js?v=1:10:5)',
    '    at https://yanki.corp.example/assets/chat-def.js:2:9',
  ].join('\n');
  instance.report(error, 'error');
  instance.report('a string a user typed', 'rejection');
  expect(sent).toHaveLength(2);
  const [first, second] = sent;
  expect(first?.message).toBe(
    `SyntaxError: Unexpected token 'h', "…" is not valid JSON (from <email>)`,
  );
  expect(first?.stack).toBe('at parse (/assets/index-abc.js:10:5)\nat /assets/chat-def.js:2:9');
  expect(first).toMatchObject({
    kind: 'unhandled',
    platform: 'web',
    appVersion: '1.2.3',
    context: { source: 'error' },
  });
  expect(JSON.stringify(sent)).not.toMatch(/Ayşe|4711|ayse@|a string a user typed/);
  expect(second?.message).toBe('non-error value (string)');
});

test('the same error once in ten minutes, a burst of five, then one every twenty seconds', () => {
  const { instance, sent, advance } = reporter();
  for (let i = 0; i < 3; i++) instance.report(new Error('same'), 'error');
  expect(sent).toHaveLength(1);
  for (let i = 0; i < 10; i++) instance.report(new Error(`other ${String(i)}`), 'error');
  expect(sent).toHaveLength(5);
  advance(20_000);
  instance.report(new Error('later'), 'error');
  instance.report(new Error('later still'), 'error');
  expect(sent).toHaveLength(6);
  advance(10 * 60_000);
  instance.report(new Error('same'), 'error');
  expect(sent.at(-1)?.message).toBe('Error: same');
});

test("the browser's benign ResizeObserver loop notice is not reported; other errors are", () => {
  const sent: ClientErrorReport[] = [];
  const reporter = new ErrorReporter({
    platform: 'web',
    send: (report) => {
      sent.push(report);
      return Promise.resolve();
    },
    appVersion: 'test',
    origin: 'https://chat.corp.example',
  });
  const target = new EventTarget();
  const stop = watchErrors(target, () => reporter);
  for (const message of [
    'ResizeObserver loop completed with undelivered notifications.',
    'ResizeObserver loop limit exceeded',
  ])
    target.dispatchEvent(new ErrorEvent('error', { message }));
  expect(sent).toEqual([]);
  // A thrown error that merely mentions it is still reported.
  target.dispatchEvent(
    new ErrorEvent('error', {
      message: 'x',
      error: new Error('ResizeObserver loop limit exceeded'),
    }),
  );
  expect(sent).toHaveLength(1);
  stop();
});
