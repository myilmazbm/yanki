// Every catalog pair of the app (the kit's and each feature's `i18n.{tr,en}.ts`), collected from
// the source tree: the same keys and the same placeholders in both languages. Typecheck catches
// keys; this also catches `{name}` in Turkish against `{user}` in English.
import { catalogProblems } from '@yanki/i18n';
import type { Catalog } from '@yanki/i18n';
import { expect, test } from 'vitest';

const sources = import.meta.glob<Catalog>('/src/**/i18n.tr.ts', { eager: true, import: 'default' });
const translations = import.meta.glob<Catalog>('/src/**/i18n.en.ts', {
  eager: true,
  import: 'default',
});

test('every catalog has both languages with the same keys and placeholders', () => {
  expect(Object.keys(sources).length).toBeGreaterThan(0);
  const problems: string[] = [];
  for (const [path, source] of Object.entries(sources)) {
    const translation = translations[path.replace(/\.tr\.ts$/, '.en.ts')];
    if (translation === undefined) {
      problems.push(`${path}: no English file`);
      continue;
    }
    problems.push(...catalogProblems(source, translation).map((problem) => `${path}: ${problem}`));
  }
  for (const path of Object.keys(translations)) {
    if (!(path.replace(/\.en\.ts$/, '.tr.ts') in sources))
      problems.push(`${path}: no Turkish file`);
  }
  expect(problems).toEqual([]);
});
