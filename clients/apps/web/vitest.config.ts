import { defineConfig } from 'vitest/config';
import { reactCompiler } from './react-compiler.ts';

// Component tests run in jsdom: no browser download, no real network. End-to-end tests in a
// real browser belong to apps/web/e2e (m3-quality). The React Compiler runs as the build runs it
// (react-compiler.ts), over the application and over @yanki/hooks, which the tests import from
// source like the build does; test/compiler-guard.test.tsx fails without it.
export default defineConfig({
  define: { __YANKI_WEB_VERSION__: JSON.stringify('0.0.0-test') },
  plugins: [reactCompiler()],
  test: {
    name: 'web',
    environment: 'jsdom',
    include: ['test/**/*.test.{ts,tsx}'],
    setupFiles: ['./test/setup.ts'],
  },
});
