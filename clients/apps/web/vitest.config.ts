import { defineConfig } from 'vitest/config';

// Component tests run in jsdom: no browser download, no real network. End-to-end tests in a
// real browser belong to apps/web/e2e (m3-quality).
export default defineConfig({
  define: { __YANKI_WEB_VERSION__: JSON.stringify('0.0.0-test') },
  test: {
    name: 'web',
    environment: 'jsdom',
    include: ['test/**/*.test.{ts,tsx}'],
  },
});
