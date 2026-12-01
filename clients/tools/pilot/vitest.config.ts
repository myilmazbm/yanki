import { defineConfig } from 'vitest/config';

export default defineConfig({
  test: {
    name: 'pilot',
    environment: 'node',
    include: ['test/**/*.test.ts'],
  },
});
