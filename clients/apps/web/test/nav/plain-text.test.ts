// The list's last line and the notification draw a mention token only by the protocol's rule
// (docs/protocol.md "Belirtecin çizimi"): canonical, outside code, named by the typed list.
import { createTranslator } from '@yanki/i18n';
import { expect, test } from 'vitest';
import { textMessages } from '../../src/text/messages.ts';
import { plainText } from '../../src/text/plainText.ts';

const ID = '01890a5d-ac96-774b-bcce-b302099a8057';
const names = { user: () => 'Ayşe', everyone: '@kanal' };

test("the contract: a person's name gets its '@', the shared word for everyone is used as it is", () => {
  for (const locale of ['tr', 'en'] as const) {
    const everyone = createTranslator(textMessages, locale)('everyone');
    expect(everyone.startsWith('@') && !everyone.startsWith('@@')).toBe(true);
    expect(
      plainText(
        `<@everyone> <@${ID}>`,
        { userIds: [ID], everyone: true },
        { ...names, everyone },
        140,
      ),
    ).toBe(`${everyone} @Ayşe`);
  }
});

test('a token becomes a name only when the typed list names it', () => {
  const body = `<@everyone> <@${ID}> hi`;
  expect(plainText(body, { userIds: [ID], everyone: true }, names, 140)).toBe('@kanal @Ayşe hi');
  expect(plainText(body, undefined, names, 140)).toBe(`<@everyone> <@${ID}> hi`);
  expect(plainText(body, { userIds: [], everyone: false }, names, 140)).toBe(
    `<@everyone> <@${ID}> hi`,
  );
});

test('non-canonical, escaped and code tokens stay source text', () => {
  const list = { userIds: [ID], everyone: true };
  expect(plainText(`<@${ID.toUpperCase()}>`, list, names, 140)).toBe(`<@${ID.toUpperCase()}>`);
  expect(plainText('\\<@everyone>', list, names, 140)).toBe('<@everyone>');
  expect(plainText('`<@everyone>`', list, names, 140)).toBe('<@everyone>');
  expect(plainText('```\n<@everyone>\n```', list, names, 140)).toBe('<@everyone>');
  expect(plainText('**[<@everyone>](https://corp.example)**', list, names, 140)).toBe('@kanal');
});
