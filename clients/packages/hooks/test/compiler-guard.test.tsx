// These hooks are compiled by the React Compiler in the web build, so their tests run it too
// (apps/web/react-compiler.ts, P52 f). This fails when the tests run without the compiler.
import { renderHook } from '@testing-library/react';
import { useState } from 'react';
import { expect, test } from 'vitest';
import { useChatSelector } from '../src/index.js';

let outside = 'first';
const readOutside = (_key: string): string => outside;

// A hook (it calls one) returning an object, as a hook that returns a view does: the compiler
// caches the object while `key` and the state stay.
function useOutside(key: string): { readonly value: string; readonly round: number } {
  const [round] = useState(0);
  return { value: readOutside(key), round };
}

test('the tests run the code the build ships: the compiler memoizes as it does there', () => {
  const { result, rerender } = renderHook(({ key }) => useOutside(key), {
    initialProps: { key: 'a' },
  });
  expect(result.current.value).toBe('first');
  outside = 'second';
  rerender({ key: 'a' });
  // Without the compiler this would read "second": the build keeps the first answer.
  expect(result.current.value).toBe('first');
  rerender({ key: 'b' });
  expect(result.current.value).toBe('second');
});

test('the package is compiled, not only its tests', () => {
  expect(String(useChatSelector)).toMatch(/\$\[0\]/);
});
