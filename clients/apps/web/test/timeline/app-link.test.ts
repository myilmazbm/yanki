// Which links in a body are followed in the same tab (P20 (gi)): only an address of the app on
// the page's own origin; everything that only looks like one opens apart.
import { expect, test } from 'vitest';
import { formatMessageLink } from '../../src/data/messageLink.ts';
import { appAddress } from '../../src/text/appLink.ts';

const ORIGIN = 'https://yanki.corp.example';
const C = '0193a2b4-0000-7000-8000-0000000000c1';
const M = '0193a2b4-0000-7000-8000-0000000000d1';

test('a message link, a conversation, a channel and a team of the own origin are app addresses', () => {
  const link = formatMessageLink(ORIGIN, { conversationId: C, messageId: M, seq: 42n });
  expect(appAddress(link, ORIGIN)).toEqual({
    to: '/chat/$conversationId',
    conversationId: C,
    search: { seq: '42' },
  });
  expect(appAddress(`${ORIGIN}/teams/channel/${C.toUpperCase()}?thread=${M}`, ORIGIN)).toEqual({
    to: '/teams/channel/$conversationId',
    conversationId: C,
    search: { thread: M },
  });
  expect(appAddress(`${ORIGIN}/teams/${C}`, ORIGIN)).toEqual({ to: '/teams/$teamId', teamId: C });
});

test('another path, origin or scheme, user info, a port and an encoded path are not', () => {
  for (const href of [
    `${ORIGIN}/admin`,
    `${ORIGIN}/api/v1/conversations/${C}`,
    `${ORIGIN}/chat/${C}/x`,
    `${ORIGIN}/chat/%30193a2b4-0000-7000-8000-0000000000c1`,
    `${ORIGIN}/x/../chat/%2e%2e/admin`,
    'https://yanki.corp.example.evil.example/chat/' + C,
    `https://evil.example@yanki.corp.example/chat/${C}`,
    `https://user:pass@yanki.corp.example/chat/${C}`,
    `https://yanki.corp.example:8443/chat/${C}`,
    `http://yanki.corp.example/chat/${C}`,
    'mailto:a@corp.example',
  ])
    expect(appAddress(href, ORIGIN), href).toBeUndefined();
});

test("a meeting's link of the own origin is the app's: its path and fragment, nothing else", () => {
  const secret = 'q2V0LXNlY3JldC1vZi1hLXRlc3QtbWVldGluZy1saW5rLTA';
  expect(appAddress(`${ORIGIN}/meet/${C}#${secret}`, ORIGIN)).toEqual({
    to: '/meet',
    href: `/meet/${C}#${secret}`,
  });
  // A query is dropped (the route ignores it too); `/meet` alone creates.
  expect(appAddress(`${ORIGIN}/meet?x=1`, ORIGIN)).toEqual({ to: '/meet', href: '/meet' });
  for (const href of [
    `https://evil.example/meet/${C}#${secret}`,
    `https://yanki.corp.example:8443/meet/${C}`,
    `${ORIGIN}/meet/${C}/x`,
    `${ORIGIN}/meeting`,
    `${ORIGIN}/meet/not-a-meeting`,
  ])
    expect(appAddress(href, ORIGIN), href).toBeUndefined();
});
