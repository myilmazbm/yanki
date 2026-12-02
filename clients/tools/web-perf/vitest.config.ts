import { defineConfig } from 'vitest/config';

// The tool's own checks (shown.test.ts): no browser, so the workspace's projects are not used.
export default defineConfig({
  test: {
    name: 'web-perf',
    environment: 'node',
    include: ['*.test.ts'],
  },
});
