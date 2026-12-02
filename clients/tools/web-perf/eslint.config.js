import { yankiConfig } from '@yanki/config/eslint';

/** What the page-side code uses (probe.js, and the callbacks measure.mjs evaluates in the page). */
const pageGlobals = Object.fromEntries(
  [
    'document',
    'window',
    'history',
    'dispatchEvent',
    'requestAnimationFrame',
    'MutationObserver',
    'PopStateEvent',
    'KeyboardEvent',
    'HTMLTextAreaElement',
    'IDBObjectStore',
    'IDBIndex',
    'getComputedStyle',
    'addEventListener',
    'removeEventListener',
    // shown.ts's rule, put in front of probe.js by measure.mjs.
    'rowShown',
  ].map((name) => [name, 'readonly']),
);

export default [
  ...yankiConfig({ tsconfigRootDir: import.meta.dirname, node: true }),
  {
    files: ['probe.js', 'measure.mjs'],
    languageOptions: { globals: pageGlobals },
  },
  // A command-line tool: its output is the report.
  { files: ['measure.mjs'], rules: { 'no-console': 'off' } },
];
