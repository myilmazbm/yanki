// Shared ESLint 9 flat-config presets for the Yanki client workspace.
//
// Usage from a package (`packages/<name>/eslint.config.js`):
//
//   import { yankiConfig } from '@yanki/config/eslint';
//   export default yankiConfig({ tsconfigRootDir: import.meta.dirname, platformAgnostic: true });

import { existsSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import js from '@eslint/js';
import prettier from 'eslint-config-prettier';
import importX from 'eslint-plugin-import-x';
import jsxA11y from 'eslint-plugin-jsx-a11y';
import reactHooks from 'eslint-plugin-react-hooks';
import globals from 'globals';
import tseslint from 'typescript-eslint';

/** Paths that are never linted (generated code, build output, caches). */
export const ignores = [
  '**/node_modules/**',
  '**/dist/**',
  '**/coverage/**',
  '**/.turbo/**',
  '**/src/gen/**',
];

/**
 * Packages that `@yanki/core` must never import. `@yanki/core` runs unchanged on the React web
 * app, the Tauri desktop shell and React Native, so anything platform-specific has to arrive
 * through the injected `Platform` / `TimerHost` / `WebSocketFactory` seams instead.
 */
export const forbiddenCoreImports = [
  { group: ['react', 'react/*'], message: 'packages/core is platform-agnostic: no React.' },
  {
    group: ['react-dom', 'react-dom/*'],
    message: 'packages/core is platform-agnostic: no React DOM.',
  },
  {
    group: ['react-native', 'react-native/*', 'expo', 'expo-*'],
    message: 'packages/core is platform-agnostic: no React Native.',
  },
  { group: ['@tauri-apps/*'], message: 'packages/core is platform-agnostic: no Tauri APIs.' },
  {
    group: ['next', 'next/*', 'vue', 'svelte', '@angular/*'],
    message: 'packages/core is platform-agnostic: no UI framework imports.',
  },
];

/** Browser/DOM globals `@yanki/core` must not reach for. */
export const forbiddenCoreGlobals = [
  { name: 'window', message: 'Use the injected Platform/TimerHost seam instead of `window`.' },
  { name: 'document', message: 'packages/core never touches the DOM.' },
  { name: 'localStorage', message: 'Use the `Storage` interface instead of `localStorage`.' },
  { name: 'sessionStorage', message: 'Use the `Storage` interface instead of `sessionStorage`.' },
  { name: 'navigator', message: 'Pass platform details through `ClientInfo` / `Platform`.' },
  { name: 'location', message: 'Pass the WebSocket URL through `WsClientOptions.url`.' },
  { name: 'fetch', message: 'M0 core is WebSocket-only; HTTP arrives through an injected seam.' },
];

/**
 * Package boundaries of every React package: workspace packages are imported through their
 * entry points only, and test helpers never reach shipped code.
 */
export const forbiddenReactImports = [
  {
    group: ['@yanki/*/src', '@yanki/*/src/*', '@yanki/*/test', '@yanki/*/test/*'],
    message: 'Import a workspace package through its entry point (its package.json "exports").',
  },
  {
    group: ['@yanki/test-utils', '@yanki/test-utils/*'],
    message: '@yanki/test-utils is for tests only.',
  },
];

/**
 * Imports `@yanki/hooks` must not use: the web, desktop and mobile apps share it, so it is React
 * only (no DOM renderer, no React Native).
 */
export const forbiddenSharedReactImports = [
  { group: ['react-dom', 'react-dom/*'], message: 'Shared React code: no React DOM.' },
  {
    group: ['react-native', 'react-native/*', 'expo', 'expo-*'],
    message: 'Shared React code: no React Native.',
  },
  { group: ['@tauri-apps/*'], message: 'Shared React code: no Tauri APIs.' },
];

/**
 * Text operations that ignore the user's language (P16 (c)). Turkish has a dotted and a dotless
 * i, so `'i'.toUpperCase()` is `I`, not `İ`, and the default `sort` orders by code unit (`Ç` after
 * `Z`). Casing and ordering of what users read go through `@yanki/i18n` (`toUpper`, `toLower`,
 * `nameCollator`, `sortByText`). A comparison of protocol tokens that really is ASCII-only says so
 * in an `eslint-disable-next-line` comment with its reason.
 */
export const localeBlindText = [
  {
    selector: 'CallExpression[callee.property.name=/^to(Upper|Lower)Case$/][arguments.length=0]',
    message: "Casing depends on the language: use toUpper/toLower from '@yanki/i18n'.",
  },
  {
    selector:
      'CallExpression[callee.property.name=/^toLocale(Upper|Lower)Case$/][arguments.length=0]',
    message:
      "Without a locale this uses the browser's language: use toUpper/toLower from '@yanki/i18n'.",
  },
  {
    selector: "CallExpression[callee.property.name='localeCompare']",
    message: "Compare text with nameCollator(locale) or sortByText from '@yanki/i18n'.",
  },
  {
    selector: 'CallExpression[callee.property.name=/^(sort|toSorted)$/][arguments.length=0]',
    message:
      "A sort without a comparator orders by code unit: pass a comparator, or use sortByText from '@yanki/i18n' for text.",
  },
];

/**
 * React rules: the hooks rules and the React Compiler's diagnostics (`eslint-plugin-react-hooks`
 * 7 ships them in `recommended`). All are errors: a component the compiler skips is a silent
 * performance regression.
 */
function reactRules() {
  const recommended = reactHooks.configs.flat.recommended;
  return {
    files: ['**/*.ts', '**/*.tsx'],
    plugins: recommended.plugins,
    rules: Object.fromEntries(Object.keys(recommended.rules).map((rule) => [rule, 'error'])),
  };
}

/**
 * `import-x/no-restricted-paths` zones that keep each feature folder to itself: a feature never
 * imports another feature's files. The router, the shell and the catalogs collect features; a
 * feature reaches shared code (`platform/`, `ui/`, `data/`, …) and nothing of its siblings.
 *
 * @param {string} root Absolute package root.
 * @param {string} featuresDir Features folder relative to `root`, e.g. `src/features`.
 */
function featureZones(root, featuresDir) {
  const absolute = join(root, featuresDir);
  if (!existsSync(absolute)) return [];
  return readdirSync(absolute, { withFileTypes: true })
    .filter((entry) => entry.isDirectory())
    .map((entry) => ({
      target: `./${featuresDir}/${entry.name}`,
      from: `./${featuresDir}`,
      except: [`./${entry.name}`],
      message: 'A feature does not import another feature; move shared code out of features/.',
    }));
}

/**
 * Build the flat config for one package.
 *
 * @param {object} options
 * @param {string} options.tsconfigRootDir Absolute path of the package root (`import.meta.dirname`).
 * @param {boolean} [options.platformAgnostic] Apply the `@yanki/core` boundary rules to `src/**`.
 * @param {boolean} [options.node] Allow Node globals (tooling, mock server, tests).
 * @param {false | 'web' | 'shared'} [options.react] React code: `web` adds the DOM and the
 *   accessibility rules (web app, desktop webview); `shared` is React without DOM or React Native
 *   (`@yanki/hooks`, which mobile also uses).
 * @param {string} [options.featureBoundaries] Features folder (relative) whose subfolders may not
 *   import each other.
 * @param {string[]} [options.extraIgnores] Additional ignore globs.
 * @returns {import('typescript-eslint').ConfigArray}
 */
export function yankiConfig({
  tsconfigRootDir,
  platformAgnostic = false,
  node = false,
  react = false,
  featureBoundaries,
  extraIgnores = [],
} = {}) {
  return tseslint.config(
    { ignores: [...ignores, ...extraIgnores] },
    js.configs.recommended,
    ...tseslint.configs.strictTypeChecked,
    ...tseslint.configs.stylisticTypeChecked,
    {
      languageOptions: {
        parserOptions: { projectService: true, tsconfigRootDir },
        globals: node ? globals.node : {},
      },
      linterOptions: { reportUnusedDisableDirectives: 'error' },
      rules: {
        // Correctness first: an unhandled rejection in a realtime client loses messages.
        '@typescript-eslint/no-floating-promises': 'error',
        '@typescript-eslint/no-misused-promises': 'error',
        '@typescript-eslint/switch-exhaustiveness-check': 'error',
        // `any` is banned outright; `unknown` + narrowing is always available.
        '@typescript-eslint/no-explicit-any': 'error',
        '@typescript-eslint/no-non-null-assertion': 'error',
        '@typescript-eslint/consistent-type-imports': [
          'error',
          { prefer: 'type-imports', fixStyle: 'separate-type-imports' },
        ],
        '@typescript-eslint/no-unused-vars': [
          'error',
          { argsIgnorePattern: '^_', varsIgnorePattern: '^_', caughtErrorsIgnorePattern: '^_' },
        ],
        'no-console': ['error', { allow: ['warn', 'error', 'info'] }],
        eqeqeq: ['error', 'always', { null: 'ignore' }],
      },
    },
    // Type-aware rules cannot run on plain JS config files.
    {
      files: ['**/*.js', '**/*.mjs', '**/*.cjs'],
      extends: [tseslint.configs.disableTypeChecked],
      languageOptions: { globals: globals.node },
    },
    ...(platformAgnostic
      ? [
          {
            files: ['src/**/*.ts'],
            plugins: { 'import-x': importX },
            rules: {
              'no-restricted-imports': ['error', { patterns: forbiddenCoreImports }],
              'no-restricted-globals': ['error', ...forbiddenCoreGlobals],
              // Node built-ins would break the React Native and browser targets.
              'import-x/no-nodejs-modules': 'error',
            },
          },
        ]
      : []),
    ...(react === false
      ? []
      : [
          reactRules(),
          ...(react === 'web'
            ? [
                { files: ['**/*.tsx'], ...jsxA11y.flatConfigs.recommended },
                {
                  files: ['src/**/*.{ts,tsx}'],
                  languageOptions: { globals: globals.browser },
                  rules: {
                    'no-restricted-imports': ['error', { patterns: forbiddenReactImports }],
                    'no-restricted-syntax': ['error', ...localeBlindText],
                  },
                },
              ]
            : [
                {
                  files: ['src/**/*.{ts,tsx}'],
                  rules: {
                    'no-restricted-imports': [
                      'error',
                      { patterns: [...forbiddenReactImports, ...forbiddenSharedReactImports] },
                    ],
                    'no-restricted-globals': ['error', ...forbiddenCoreGlobals],
                    'no-restricted-syntax': ['error', ...localeBlindText],
                  },
                },
              ]),
        ]),
    ...(featureBoundaries === undefined
      ? []
      : [
          {
            files: [`${featureBoundaries}/**/*.{ts,tsx}`],
            plugins: { 'import-x': importX },
            rules: {
              'import-x/no-restricted-paths': [
                'error',
                {
                  basePath: tsconfigRootDir,
                  zones: featureZones(tsconfigRootDir, featureBoundaries),
                },
              ],
            },
          },
        ]),
    // Tests may use Node built-ins and loose assertions.
    {
      files: ['test/**/*.{ts,tsx}', '**/*.test.{ts,tsx}', 'scripts/**/*.{ts,js,mjs}'],
      languageOptions: { globals: globals.node },
      rules: {
        '@typescript-eslint/no-unsafe-assignment': 'off',
        '@typescript-eslint/no-unsafe-member-access': 'off',
        '@typescript-eslint/no-unsafe-argument': 'off',
        'no-console': 'off',
      },
    },
    prettier,
  );
}

export default yankiConfig;
