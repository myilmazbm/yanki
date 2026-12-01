// Flow 10 (flows.md): a draft is the user's local data and survives a reload (P20 (by)).
import { expect, test } from './fixtures.ts';
import { composer, startDirectChat, textsOf } from './chat.ts';
import { PEOPLE } from './people.ts';

test('a draft survives a reload', async ({ pair }) => {
  // Known defect (m3-quality, step A; the fix of m3-web-fixes1 does not hold in Edge): the draft is
  // written on `pagehide`, but a reload right after typing still loses it (the write does not
  // complete before the page goes). After a pause of a second it survives. Remove with the fix.
  test.fail(true, 'a draft typed just before a reload is lost (pagehide write does not complete)');
  const [ada, can] = await pair(PEOPLE.drafts);
  const t = textsOf(ada);
  const { page } = ada;
  const conversationId = await startDirectChat(page, t, can.displayName);

  await composer(page, t).fill('yarım kalan taslak');
  await page.reload();
  await page.goto(`/chat/${conversationId}`);
  await expect(composer(page, t)).toHaveValue('yarım kalan taslak');
});
