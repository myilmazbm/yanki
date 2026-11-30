// Colours and sizes come from the tokens (K3: the brand changes in one file). Tailwind compiles an
// arbitrary value such as `bg-[#123456]` or `text-[13px]` anyway, so this scans every source file
// of the app for arbitrary values that carry a colour or a number.
import { readdirSync, readFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { expect, test } from 'vitest';

const root = join(import.meta.dirname, '../../src');

/** Reviewed exceptions: `file: value`, each with its reason. */
const allowed = new Set([
  // Viewport bounds of a dialog, not theme values: at most 85% of the viewport high and a 1rem
  // margin to its sides on narrow screens.
  'ui/Dialog.tsx: max-h-[85vh]',
  'ui/Dialog.tsx: w-[calc(100vw-2rem)]',
]);

// CSS system colours: the only colour names a component may use (forced-colors styling).
const systemColours = new Set([
  'accentcolor',
  'accentcolortext',
  'activetext',
  'buttonborder',
  'buttonface',
  'buttontext',
  'canvas',
  'canvastext',
  'field',
  'fieldtext',
  'graytext',
  'highlight',
  'highlighttext',
  'linktext',
  'mark',
  'marktext',
  'selecteditem',
  'selecteditemtext',
  'visitedtext',
]);

const colourUtilities =
  /(?:^|[:-])(?:bg|text|border(?:-[xysetrbl])?|outline|ring|fill|stroke|shadow|from|via|to|decoration|accent|caret|divide|placeholder)$/;
const colourOrNumber = /#[0-9a-f]{3,8}\b|\b(?:rgba?|hsla?|hwb|oklch|oklab|lab|lch|color)\(|\d/i;

function sourceFiles(directory: string): string[] {
  return readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return sourceFiles(path);
    return /\.(?:ts|tsx)$/.test(entry.name) ? [path] : [];
  });
}

/** Arbitrary values (`prefix-[value]`, `[property:value]`) that are colour or size literals. */
function literals(source: string): string[] {
  const found: string[] = [];
  for (const match of source.matchAll(/([\w:&/.-]*)\[([^\]\s'"`]+)\]/g)) {
    const [whole, prefix = '', value = ''] = match;
    if (value.startsWith('var(') || value.startsWith('--')) continue;
    // Variants (`data-[state=open]:`, `aria-[current=page]:`) and selectors (`[&_svg]:`) are
    // conditions, not values.
    if (value.includes('=') || value.startsWith('&')) continue;
    if (colourOrNumber.test(value)) {
      found.push(whole);
      continue;
    }
    const utility = prefix.replace(/-$/, '');
    const name = value.includes(':') ? value.slice(value.indexOf(':') + 1) : value;
    if (
      (colourUtilities.test(utility) || value.includes(':')) &&
      /^[a-z]+$/i.test(name) &&
      !systemColours.has(name.toLowerCase())
    )
      found.push(whole);
  }
  return found;
}

test('no colour or size literal in an arbitrary Tailwind value', () => {
  const problems = sourceFiles(root).flatMap((file) => {
    const name = relative(root, file).replaceAll('\\', '/');
    // Comments may show what not to write.
    const code = readFileSync(file, 'utf8')
      .replace(/\/\*[\s\S]*?\*\//g, '')
      .replace(/(^|[^:])\/\/.*$/gm, '$1');
    return literals(code)
      .map((value) => `${name}: ${value}`)
      .filter((entry) => !allowed.has(entry));
  });
  expect(problems).toEqual([]);
});

test('the scan finds literals', () => {
  expect(
    literals('cx("bg-[#3b55ce] text-[13px] hover:bg-[red] [color:blue] p-[7px] bg-[Canvas]")'),
  ).toEqual(['bg-[#3b55ce]', 'text-[13px]', 'hover:bg-[red]', '[color:blue]', 'p-[7px]']);
});
