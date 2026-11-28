import { defineConfig } from 'vitest/config';

export default defineConfig({
  test: {
    name: 'storage-idb',
    environment: 'node',
    include: ['test/**/*.test.ts'],
  },
});
