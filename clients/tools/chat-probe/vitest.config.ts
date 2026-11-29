import { defineConfig } from 'vitest/config';

export default defineConfig({
  test: {
    name: 'chat-probe',
    environment: 'node',
    include: ['test/**/*.test.ts'],
  },
});
