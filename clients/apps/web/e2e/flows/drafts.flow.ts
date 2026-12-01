// Flow 10 (flows.md): a draft is the user's local data and survives a reload (P20 (by)).
import { expect, test } from './fixtures.ts';
import { composer, startDirectChat, textsOf } from './chat.ts';
import { PEOPLE } from './people.ts';

test('a draft survives a reload', async ({ pair }) => {
  // Known defect (reported by m3-quality, step A): the draft store saves 400 ms after the last
  // keystroke and nothing saves on page hide, so a reload or a closed tab right after typing loses
  // the draft. Remove this line with the fix; the flow then must pass.
  test.fail(true, 'draft written less than 400 ms before a reload is lost (no save on page hide)');
  const [ada, can] = await pair(PEOPLE.drafts);
  const t = textsOf(ada);
  const { page } = ada;
  const conversationId = await startDirectChat(page, t, can.displayName);

  await composer(page, t).fill('yarım kalan taslak');
  await page.reload();
  await page.goto(`/chat/${conversationId}`);
  await expect(composer(page, t)).toHaveValue('yarım kalan taslak');
});
