import { defineConfig } from 'vitest/config';
// The React Compiler as the web build runs it over these hooks (one definition, in the web
// application, whose build compiles this package from source); test/compiler-guard.test.tsx fails
// without it.
import { reactCompiler } from '../../apps/web/react-compiler.js';

// Hooks are tested with Testing Library's renderHook in jsdom (no browser).
export default defineConfig({
  plugins: [reactCompiler()],
  test: {
    name: 'hooks',
    environment: 'jsdom',
    include: ['test/**/*.test.{ts,tsx}'],
  },
});
