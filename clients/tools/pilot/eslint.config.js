import { yankiConfig } from '@yanki/config/eslint';

export default [
  ...yankiConfig({ tsconfigRootDir: import.meta.dirname, node: true }),
  // A command-line tool: what it prints is its answer.
  { files: ['src/**/*.ts'], rules: { 'no-console': 'off' } },
];
