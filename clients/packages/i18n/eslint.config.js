import { yankiConfig } from '@yanki/config/eslint';

export default [
  ...yankiConfig({ tsconfigRootDir: import.meta.dirname, platformAgnostic: true }),
  // `@yanki/i18n/web` is the browser-only entry: it may touch the document, navigator and local storage.
  { files: ['src/web/**/*.ts'], rules: { 'no-restricted-globals': 'off' } },
];
