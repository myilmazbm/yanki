// The committed stylesheet is the web's copy of the tokens: it must equal the rendering of
// src/. With YANKI_UPDATE_TOKENS=1 the test rewrites it instead of failing.
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { format, resolveConfig } from 'prettier';
import { expect, test } from 'vitest';
import { renderTokensCss } from '../src/css.js';

const path = fileURLToPath(new URL('../css/tokens.css', import.meta.url));

test('css/tokens.css is generated from the tokens', async () => {
  // Formatted like the rest of the workspace, so `pnpm format:check` accepts the file.
  const options = await resolveConfig(path);
  const expected = await format(renderTokensCss(), { ...options, parser: 'css' });
  if (process.env.YANKI_UPDATE_TOKENS === '1') {
    writeFileSync(path, expected);
    return;
  }
  const actual = existsSync(path) ? readFileSync(path, 'utf8').replace(/\r\n/g, '\n') : '';
  expect(
    actual,
    'css/tokens.css is stale: run `YANKI_UPDATE_TOKENS=1 pnpm --filter @yanki/tokens test`',
  ).toBe(expected);
});
