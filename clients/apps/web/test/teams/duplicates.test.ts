// A second channel with a name the team already shows is not created, and a team name the user
// already has is noted (P20 (fz)): both compare by the product's folding.
import type { Channel, Team } from '@yanki/core';
import { expect, test } from 'vitest';
import { sameNamedChannel, sameNamedTeams } from '../../src/features/teams/rules.ts';

function channel(id: string, patch: Partial<Channel> = {}): Channel {
  return {
    id,
    teamId: 't',
    visibility: 'public',
    general: false,
    archived: false,
    memberCount: 1,
    isMember: false,
    ...patch,
  };
}

const known = [
  channel('g', { general: true, isMember: true }),
  channel('s', { title: 'Sevkiyat O1' }),
  channel('i', { title: 'İşler' }),
];

test('the same name under case, Turkish letters and spaces is the channel the team shows', () => {
  expect(sameNamedChannel('GENEL', known, 'Genel')?.id).toBe('g');
  expect(sameNamedChannel(' genel ', known, 'Genel')?.id).toBe('g');
  expect(sameNamedChannel('sevkiyat   o1', known, 'Genel')?.id).toBe('s');
  expect(sameNamedChannel('isler', known, 'Genel')?.id).toBe('i');
  expect(sameNamedChannel('IŞLER', known, 'Genel')?.id).toBe('i');
  expect(sameNamedChannel('ışler', known, 'Genel')?.id).toBe('i');
  // Another name, or nothing typed, blocks nothing.
  expect(sameNamedChannel('sevkiyat-O1', known, 'Genel')).toBeUndefined();
  expect(sameNamedChannel('  ', known, 'Genel')).toBeUndefined();
  // A private channel the user cannot see is not in what the client knows: it never blocks.
  expect(sameNamedChannel('gizli', known, 'Genel')).toBeUndefined();
});

test('a team name the user already has is found, folded, among several', () => {
  const teams: Team[] = [
    { id: 'a', name: 'Operasyon O1', role: 'owner', generalChannelId: 'ga' },
    { id: 'b', name: 'OPERASYON o1', role: 'member', generalChannelId: 'gb' },
    { id: 'c', name: 'Depo', role: 'member', generalChannelId: 'gc' },
  ];
  expect(sameNamedTeams('operasyon O1', teams).map((team) => team.id)).toEqual(['a', 'b']);
  expect(sameNamedTeams('Kalite', teams)).toEqual([]);
});
