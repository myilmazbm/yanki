// The component tests run the React Compiler as the production build does (react-compiler.ts, P52
// f): a component that reads changing state through a plain function during render passed its
// tests without the compiler and showed a stale value in the built application (m5-e2e-calls, D3).
// This fails when the tests run without the compiler, or with options the build does not use.
import { render, screen } from '@testing-library/react';
import { expect, test } from 'vitest';
import { REACT_COMPILER_OPTIONS } from '../react-compiler.ts';
import { NamePlaceholder } from '../src/data/NamePlaceholder.tsx';

let outside = 'first';
const readOutside = (_label: string): string => outside;

function Reader({ label }: { readonly label: string }) {
  return <span data-testid="reader">{readOutside(label)}</span>;
}

test('the tests run the code the build ships: the compiler memoizes as it does there', () => {
  const { rerender } = render(<Reader label="a" />);
  expect(screen.getByTestId('reader').textContent).toBe('first');
  outside = 'second';
  rerender(<Reader label="a" />);
  // Without the compiler this would read "second": the build keeps the first answer.
  expect(screen.getByTestId('reader').textContent).toBe('first');
  rerender(<Reader label="b" />);
  expect(screen.getByTestId('reader').textContent).toBe('second');
});

test('the application is compiled with the build options, not only the tests', () => {
  // A product component carries the compiler's cache (its runtime's `c`, sized slots `$[n]`).
  expect(String(NamePlaceholder)).toMatch(/\$\[0\]/);
  // The build passes these options; a change is made in react-compiler.ts for both at once.
  expect(REACT_COMPILER_OPTIONS).toEqual({});
});
