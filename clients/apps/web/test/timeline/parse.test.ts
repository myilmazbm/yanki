// The body format of K12 (docs/protocol.md "Mesaj gövdesinin biçimi (K12)"): what becomes a
// structure, what stays source text, and what never becomes a link.
import { describe, expect, test } from 'vitest';
import { isAllowedHref, parseBody } from '../../src/text/format.ts';
import type { Block, Inline } from '../../src/text/format.ts';

const ALICE = '0193a2b4-0000-7000-8000-0000000000a1';

/** The inlines of a body that is one paragraph. */
function inline(body: string, mentions?: Parameters<typeof parseBody>[1]): readonly Inline[] {
  const blocks = parseBody(body, mentions);
  expect(blocks).toHaveLength(1);
  const [block] = blocks;
  if (block?.t !== 'p') throw new Error(`not a paragraph: ${JSON.stringify(blocks)}`);
  return block.c;
}

const text = (v: string): Inline => ({ t: 'text', v });

describe('inline structures', () => {
  test('emphasis, strong, strikethrough and code', () => {
    expect(inline('*a* _b_ **c** __d__ ~~e~~ `f`')).toEqual([
      { t: 'em', c: [text('a')] },
      text(' '),
      { t: 'em', c: [text('b')] },
      text(' '),
      { t: 'strong', c: [text('c')] },
      text(' '),
      { t: 'strong', c: [text('d')] },
      text(' '),
      { t: 'del', c: [text('e')] },
      text(' '),
      { t: 'code', v: 'f' },
    ]);
  });

  test('CommonMark delimiter rules: intraword underscore, unmatched runs, nesting', () => {
    expect(inline('snake_case_name')).toEqual([text('snake_case_name')]);
    expect(inline('2*3*4')).toEqual([text('2'), { t: 'em', c: [text('3')] }, text('4')]);
    expect(inline('a * not emphasis *')).toEqual([text('a * not emphasis *')]);
    expect(inline('***both***')).toEqual([{ t: 'em', c: [{ t: 'strong', c: [text('both')] }] }]);
    expect(inline('~single~')).toEqual([text('~single~')]);
  });

  test('code spans take precedence and keep their content literal', () => {
    expect(inline('`` a`*b*`<@everyone> ``')).toEqual([{ t: 'code', v: 'a`*b*`<@everyone>' }]);
    expect(inline('`open')).toEqual([text('`open')]);
  });

  test('every line break in a paragraph is a hard break', () => {
    expect(inline('one\ntwo')).toEqual([text('one'), { t: 'br' }, text('two')]);
  });

  test('backslash escapes make punctuation literal', () => {
    expect(inline('\\*not\\* \\[x\\](y) \\<b>')).toEqual([text('*not* [x](y) <b>')]);
  });
});

describe('links', () => {
  test('inline links with an allowed scheme', () => {
    expect(inline('[site](https://corp.example/a_(b)) [mail](mailto:a@corp.example)')).toEqual([
      { t: 'link', href: 'https://corp.example/a_(b)', c: [text('site')] },
      text(' '),
      { t: 'link', href: 'mailto:a@corp.example', c: [text('mail')] },
    ]);
    // The title is parsed, never drawn.
    expect(inline('[x](https://a.example "title")')).toEqual([
      { t: 'link', href: 'https://a.example', c: [text('x')] },
    ]);
  });

  test('a link with any other scheme shows only its text', () => {
    for (const href of [
      'javascript:alert(1)',
      'JaVaScRiPt:alert(1)',
      'data:text/html,<script>alert(1)</script>',
      'vbscript:x',
      'file:///c:/x',
      '/relative/path',
      '//corp.example/x',
      '<java\tscript:alert(1)>',
      '<\u0001javascript:alert(1)>',
    ]) {
      const nodes = inline(`[click **me**](${href})`);
      expect(nodes.some((node) => node.t === 'link')).toBe(false);
      expect(nodes).toContainEqual({ t: 'strong', c: [text('me')] });
    }
  });

  test('autolinks: http and https only; other schemes and e-mail stay source text', () => {
    expect(inline('<https://corp.example/x>')).toEqual([
      { t: 'link', href: 'https://corp.example/x', c: [text('https://corp.example/x')] },
    ]);
    expect(inline('<mailto:a@corp.example>')).toEqual([text('<mailto:a@corp.example>')]);
    expect(inline('<a@corp.example>')).toEqual([text('<a@corp.example>')]);
    expect(inline('<javascript:alert(1)>')).toEqual([text('<javascript:alert(1)>')]);
  });

  test('bare http(s) addresses, trailing punctuation left out', () => {
    expect(inline('see https://corp.example/a?b=1. and (http://corp.example/x)')).toEqual([
      text('see '),
      { t: 'link', href: 'https://corp.example/a?b=1', c: [text('https://corp.example/a?b=1')] },
      text('. and ('),
      { t: 'link', href: 'http://corp.example/x', c: [text('http://corp.example/x')] },
      text(')'),
    ]);
    expect(inline('www.corp.example a@corp.example ftp://corp.example')).toEqual([
      text('www.corp.example a@corp.example ftp://corp.example'),
    ]);
  });

  test('images, reference links and raw HTML are their source text', () => {
    expect(inline('![alt](https://corp.example/i.png)')).toEqual([
      text('![alt](https://corp.example/i.png)'),
    ]);
    expect(inline('[x][ref]')).toEqual([text('[x][ref]')]);
    expect(inline('<img src=x onerror="alert(1)"> &amp; <b>*b*</b>')).toEqual([
      text('<img src=x onerror="alert(1)"> &amp; <b>'),
      { t: 'em', c: [text('b')] },
      text('</b>'),
    ]);
  });
});

describe('mention tokens', () => {
  test('a token is a mention only when the typed list names it', () => {
    expect(inline(`hi <@${ALICE}> <@everyone>`, { userIds: [ALICE], everyone: true })).toEqual([
      text('hi '),
      { t: 'mention', userId: ALICE },
      text(' '),
      { t: 'everyone' },
    ]);
    expect(inline(`hi <@${ALICE}> <@everyone>`)).toEqual([text(`hi <@${ALICE}> <@everyone>`)]);
  });

  test('escaped, upper-case and in-code tokens are text', () => {
    const list = { userIds: [ALICE], everyone: true };
    expect(inline(`\\<@${ALICE}>`, list)).toEqual([text(`<@${ALICE}>`)]);
    const upper = ALICE.toUpperCase();
    expect(inline(`<@${upper}>`, { userIds: [upper] })).toEqual([text(`<@${upper}>`)]);
    expect(inline('`<@everyone>`', list)).toEqual([{ t: 'code', v: '<@everyone>' }]);
    expect(inline(`[to <@${ALICE}>](https://a.example)`, list)).toEqual([
      {
        t: 'link',
        href: 'https://a.example',
        c: [text('to '), { t: 'mention', userId: ALICE }],
      },
    ]);
  });
});

describe('blocks', () => {
  test('fenced code keeps its text and language hint; an unclosed fence runs to the end', () => {
    expect(parseBody('```ts extra\nconst a = 1;\n*b*\n```\nafter')).toEqual<Block[]>([
      { t: 'pre', v: 'const a = 1;\n*b*', lang: 'ts' },
      { t: 'p', c: [text('after')] },
    ]);
    expect(parseBody('~~~\nopen')).toEqual<Block[]>([{ t: 'pre', v: 'open' }]);
  });

  test('lists and quotes nest; closed structures are paragraphs of source text', () => {
    expect(parseBody('- a\n- b\n  1. c\n\n> q\nlazy')).toEqual<Block[]>([
      {
        t: 'list',
        ordered: false,
        start: 1,
        items: [
          [{ t: 'p', c: [text('a')] }],
          [
            { t: 'p', c: [text('b')] },
            { t: 'list', ordered: true, start: 1, items: [[{ t: 'p', c: [text('c')] }]] },
          ],
        ],
      },
      { t: 'quote', c: [{ t: 'p', c: [text('q')] }] },
      { t: 'p', c: [text('lazy')] },
    ]);
    expect(parseBody('# Title\n---\n| a | b |')).toEqual<Block[]>([
      {
        t: 'p',
        c: [text('# Title'), { t: 'br' }, text('---'), { t: 'br' }, text('| a | b |')],
      },
    ]);
    expect(parseBody('    indented *code*')).toEqual<Block[]>([
      { t: 'p', c: [text('    indented '), { t: 'em', c: [text('code')] }] },
    ]);
  });

  test('no lazy continuation: an unmarked line ends a list, a line without > ends a quote', () => {
    // The finding's five lines (P20 (gl)): the total is a paragraph of its own, not the last item.
    expect(
      parseBody('Faturalar:\n- FT-1 10 TL\n- FT-2 20 TL\n- FT-3 30 TL\nToplam: 60 TL'),
    ).toEqual<Block[]>([
      { t: 'p', c: [text('Faturalar:')] },
      {
        t: 'list',
        ordered: false,
        start: 1,
        items: [
          [{ t: 'p', c: [text('FT-1 10 TL')] }],
          [{ t: 'p', c: [text('FT-2 20 TL')] }],
          [{ t: 'p', c: [text('FT-3 30 TL')] }],
        ],
      },
      { t: 'p', c: [text('Toplam: 60 TL')] },
    ]);
    // What does not change: a line indented to the content stays in the item (a nested list by
    // indent too), a blank line inside an item keeps it open, a quote of marked lines is one.
    expect(parseBody('1. a\n   more\n   - b\n\n   c\n2. d')).toEqual<Block[]>([
      {
        t: 'list',
        ordered: true,
        start: 1,
        items: [
          [
            { t: 'p', c: [text('a'), { t: 'br' }, text('more')] },
            { t: 'list', ordered: false, start: 1, items: [[{ t: 'p', c: [text('b')] }]] },
            { t: 'p', c: [text('c')] },
          ],
          [{ t: 'p', c: [text('d')] }],
        ],
      },
    ]);
    expect(parseBody('> a\n> b\n>\n> c\nafter')).toEqual<Block[]>([
      {
        t: 'quote',
        c: [
          { t: 'p', c: [text('a'), { t: 'br' }, text('b')] },
          { t: 'p', c: [text('c')] },
        ],
      },
      { t: 'p', c: [text('after')] },
    ]);
  });

  test('an ordered list starts at its number', () => {
    expect(parseBody('3. three\n4. four')).toEqual<Block[]>([
      {
        t: 'list',
        ordered: true,
        start: 3,
        items: [[{ t: 'p', c: [text('three')] }], [{ t: 'p', c: [text('four')] }]],
      },
    ]);
  });

  test('a hostile body: deep nesting and long delimiter runs finish fast', () => {
    const deep = `${'> '.repeat(2000)}x\n${'- '.repeat(2000)}y`;
    const runs = `${'*a '.repeat(1500)}${'_'.repeat(1000)}${'['.repeat(500)}`;
    const started = performance.now();
    expect(parseBody(deep).length).toBeGreaterThan(0);
    expect(parseBody(runs).length).toBe(1);
    expect(performance.now() - started).toBeLessThan(1000);
  });
});

test('isAllowedHref checks the scheme the browser will use', () => {
  expect(isAllowedHref('https://corp.example')).toBe(true);
  expect(isAllowedHref('MAILTO:a@corp.example')).toBe(true);
  expect(isAllowedHref('javascript:alert(1)')).toBe(false);
  expect(isAllowedHref('https://corp.example/\nx')).toBe(false);
  expect(isAllowedHref(' https://corp.example')).toBe(false);
});
