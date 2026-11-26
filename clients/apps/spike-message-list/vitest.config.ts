import { defineConfig } from 'vitest/config';

export default defineConfig({
  test: {
    name: 'spike-message-list',
    environment: 'node',
    include: ['test/**/*.test.ts'],
  },
});
