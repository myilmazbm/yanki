// The surfaces read the calls entry's own state through plain functions (a request in flight, a
// group's member count, a refused start's note) and are not compiled by the React Compiler: the
// compiler keeps the first answer of such a call, and the header offered no "call" in a group whose
// member count arrived after the first render (m5-e2e-calls, flow D3). This pins the directive: it
// runs the compiler over the module with the build's options (react-compiler.ts).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { transformSync } from '@babel/core';
import { expect, test } from 'vitest';
import { REACT_COMPILER_OPTIONS } from '../../react-compiler.ts';

const SOURCE = join(import.meta.dirname, '../../src/features/calls/surfaces/Surfaces.tsx');

function compiled(code: string): string {
  return (
    transformSync(code, {
      filename: 'Surfaces.tsx',
      babelrc: false,
      configFile: false,
      parserOpts: { plugins: ['typescript', 'jsx'] },
      plugins: [['babel-plugin-react-compiler', REACT_COMPILER_OPTIONS]],
    })?.code ?? ''
  );
}

test('the surfaces are left to plain React by the compiler', () => {
  const source = readFileSync(SOURCE, 'utf8');
  expect(source).toContain("'use no memo';");
  expect(compiled(source)).not.toContain('react/compiler-runtime');
  // The same module without the directive is memoized: the check above is not vacuous.
  expect(compiled(source.replace("'use no memo';", ''))).toContain('react/compiler-runtime');
});
