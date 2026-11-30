import { defineConfig } from 'vitest/config';

// Hooks are tested with Testing Library's renderHook in jsdom (no browser).
export default defineConfig({
  test: {
    name: 'hooks',
    environment: 'jsdom',
    include: ['test/**/*.test.{ts,tsx}'],
  },
});
