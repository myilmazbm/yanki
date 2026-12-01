// A hostile body reaches the DOM as text: no element the format does not define, links only with
// the allowed schemes and without opener or referrer (T13).
import { cleanup, render } from '@testing-library/react';
import { afterEach, expect, test } from 'vitest';
import { Body } from '../../src/features/timeline/format/Body.tsx';
import { FakeChat, OTHER, providers } from './chat.tsx';

afterEach(cleanup);

const HOSTILE = [
  '<script>alert(1)</script><img src=x onerror=alert(1)><iframe src="https://corp.example"></iframe>',
  '<svg onload=alert(1)> <a href="javascript:alert(1)">x</a> &lt;b&gt; &#60;script&#62;',
  '[a](javascript:alert(1)) [b](data:text/html,x) [c](<java\tscript:x>) ![i](https://corp.example/i.png)',
  '[ok](https://corp.example/p?q=1 "t") <https://corp.example> https://corp.example/x [m](mailto:a@corp.example)',
  '```html\n<script>alert(1)</script>\n```',
  `> **<@${OTHER}>** <@everyone>`,
].join('\n\n');

const ALLOWED_TAGS = new Set([
  'DIV',
  'P',
  'BR',
  'EM',
  'STRONG',
  'DEL',
  'CODE',
  'PRE',
  'A',
  'SPAN',
  'BLOCKQUOTE',
  'UL',
  'OL',
  'LI',
]);

test('a hostile body draws only the format’s elements, as text', async () => {
  const chat = new FakeChat();
  const { container, findByText } = render(
    <Body body={HOSTILE} mentions={{ userIds: [OTHER], everyone: false }} />,
    { wrapper: providers(chat) },
  );
  await findByText('@Name 0b');
  const elements = [...container.querySelectorAll('*')];
  expect(elements.filter((element) => !ALLOWED_TAGS.has(element.tagName))).toEqual([]);
  for (const element of elements)
    for (const attribute of element.getAttributeNames())
      expect(attribute.startsWith('on'), `${element.tagName} ${attribute}`).toBe(false);
  const links = [...container.querySelectorAll('a')];
  expect(links.map((link) => link.getAttribute('href'))).toEqual([
    'https://corp.example/p?q=1',
    'https://corp.example',
    'https://corp.example/x',
    'mailto:a@corp.example',
  ]);
  for (const link of links) expect(link.getAttribute('rel')).toBe('noopener noreferrer');
  // The source of the closed structures is shown as written.
  expect(container.textContent).toContain('<script>alert(1)</script><img src=x onerror=alert(1)>');
  expect(container.textContent).toContain('![i](https://corp.example/i.png)');
  // `everyone` is not in the list: the token stays text.
  expect(container.textContent).toContain('<@everyone>');
});
