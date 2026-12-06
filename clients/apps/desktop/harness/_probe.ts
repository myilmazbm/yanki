await import('./_hooks.ts');
const t = await import('../../web/e2e/flows/text.ts');
console.log(Object.keys(t.texts('tr')).length, t.texts('tr').composer('fieldLabel'));
const f = await import('../../web/e2e/flows/files.ts');
console.log(typeof f.chooseFiles);
const c = await import('../../web/e2e/flows/chat.ts');
console.log(typeof c.send);
const { expect } = await import('../../web/e2e/flows/fixtures.ts');
try {
  expect(1).toBe(2);
} catch (e) {
  console.log('expect works', String(e).slice(0, 60));
}
