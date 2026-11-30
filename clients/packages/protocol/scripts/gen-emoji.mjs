// Generates api/emoji/emoji-15.1.txt: the reaction emoji set of docs/protocol.md ("Reaksiyon (T3)", P11).
//
// The set is every sequence of status `fully-qualified` in Unicode Emoji 15.1's emoji-test.txt. The pinned data
// package @unicode/unicode-15.1.0 carries Emoji_Test (every sequence of emoji-test.txt, in its order, without the
// status) and RGI_Emoji (the RGI sets of emoji-sequences.txt and emoji-zwj-sequences.txt). The fully-qualified
// sequences are the emoji-test.txt sequences that are RGI, without the single code points that are emoji components
// (the five skin tone modifiers and the four hair components, status `component` there). The count is checked
// against emoji-test.txt's own summary line.
//
// Usage: node scripts/gen-emoji.mjs [--check]   (--check fails when the committed file differs)

import { readFileSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import components from '@unicode/unicode-15.1.0/Binary_Property/Emoji_Component/code-points.mjs';
import emojiTest from '@unicode/unicode-15.1.0/Sequence_Property/Emoji_Test/index.mjs';
import rgi from '@unicode/unicode-15.1.0/Sequence_Property/RGI_Emoji/index.mjs';

const PACKAGE = '@unicode/unicode-15.1.0';
const PACKAGE_VERSION = '2.1.0';
// The installed package must be the pinned one: the header names it as the source.
const installed = JSON.parse(
  readFileSync(createRequire(import.meta.url).resolve(`${PACKAGE}/package.json`), 'utf8'),
).version;
if (installed !== PACKAGE_VERSION) {
  throw new Error(`${PACKAGE} ${installed} is installed; the generator expects ${PACKAGE_VERSION}`);
}
const FULLY_QUALIFIED_COUNT = 3773; // emoji-test.txt 15.1, "# fully-qualified : 3773"

const componentSet = new Set(components);
const isComponent = (sequence) =>
  [...sequence].length === 1 && componentSet.has(sequence.codePointAt(0));
const rgiSet = new Set(rgi);
const emoji = emojiTest.filter((sequence) => rgiSet.has(sequence) && !isComponent(sequence));

if (emoji.length !== FULLY_QUALIFIED_COUNT) {
  throw new Error(
    `expected ${FULLY_QUALIFIED_COUNT} fully-qualified sequences, got ${emoji.length}`,
  );
}
if (new Set(emoji).size !== emoji.length) throw new Error('duplicate sequences');

const header = [
  '# Yanki reaction emoji set (docs/protocol.md, "Reaksiyon (T3)", P11). Generated; do not edit.',
  "# Every fully-qualified sequence of Unicode Emoji 15.1 emoji-test.txt, in that file's order,",
  '# one per line, UTF-8, LF, compared code point for code point. Lines starting with "# " (number',
  '# sign, space) are comments; the keycap #️⃣ is a sequence, not a comment.',
  `# Source: npm package ${PACKAGE} ${PACKAGE_VERSION} (MIT licence), data from the Unicode Character`,
  '# Database and Unicode Emoji 15.1, Unicode License v3 (https://www.unicode.org/license.txt).',
  '# Generator: clients/packages/protocol/scripts/gen-emoji.mjs (pnpm gen in @yanki/protocol).',
  `# Count: ${emoji.length}`,
];
const text = `${[...header, ...emoji].join('\n')}\n`;

const here = dirname(fileURLToPath(import.meta.url));
const target = join(here, '..', '..', '..', '..', 'api', 'emoji', 'emoji-15.1.txt');

if (process.argv.includes('--check')) {
  let current = '';
  try {
    current = readFileSync(target, 'utf8');
  } catch {
    // missing file: reported below
  }
  if (current !== text) {
    console.error(`${target} is out of date; run node scripts/gen-emoji.mjs`);
    process.exit(1);
  }
} else {
  writeFileSync(target, text, 'utf8');
}
