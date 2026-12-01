// Flow B9 (found in step B, flows.md): two members write the first messages of a new channel at
// about the same time; each screen shows both, in the server's order.
import { expect, test } from './fixtures.ts';
import { openConversation, send, serverHistory, shownBodies, textsOf } from './chat.ts';
import { PEOPLE_M } from './people.ts';
import { channelByApi } from './teams.ts';

test('first messages of a new channel written at once reach both screens', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE_M.firstMessages);
  const t = textsOf(ada);
  for (const round of [1, 2, 3, 4]) {
    const channelId = await channelByApi(ada, [can], `Eş ${String(round)}`, `eş ${String(round)}`);
    await openConversation(ada.page, t, channelId);
    await openConversation(can.page, t, channelId);
    await Promise.all([send(ada.page, t, 'Önce ben'), send(can.page, t, 'Sonra ben')]);
    await expect.poll(async () => (await serverHistory(ada.api, channelId)).length).toBe(2);
    const order = (await serverHistory(ada.api, channelId)).map((message) => message.body);
    await expect.poll(() => shownBodies(ada.page, t)).toEqual(order);
    await expect.poll(() => shownBodies(can.page, t)).toEqual(order);
  }
});
