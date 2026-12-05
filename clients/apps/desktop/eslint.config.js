import { yankiConfig } from '@yanki/config/eslint';

export default [
  ...yankiConfig({ tsconfigRootDir: import.meta.dirname, node: true }),
  // Rust build output; the local pages are plain scripts of the shell's own origin.
  { ignores: ['src-tauri/**'] },
  {
    files: ['local/**/*.js'],
    languageOptions: {
      sourceType: 'script',
      globals: {
        window: 'readonly',
        document: 'readonly',
        navigator: 'readonly',
        setInterval: 'readonly',
      },
    },
  },
  // A command-line tool: its output is the report.
  { files: ['harness/**/*.ts'], rules: { 'no-console': 'off' } },
];
