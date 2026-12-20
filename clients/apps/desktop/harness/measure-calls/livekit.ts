// The media server's own view, through its room service with the run's key (kept in the run's folder by the web rig,
// rig/media.ts; never logged or written elsewhere): the participants of a room, with their published tracks.
import { createHmac } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { MEDIA_LIVEKIT_FOLDER } from '../../../web/e2e/rig/run-state.ts';

export interface LiveKitParticipant {
  readonly sid: string;
  readonly identity: string;
  readonly tracks: readonly {
    readonly source: string;
    readonly muted: boolean;
    readonly layers: number;
  }[];
}

function adminToken(runDir: string, room: string): { url: string; token: string } {
  const { url, apiKey, secret } = JSON.parse(
    readFileSync(join(runDir, MEDIA_LIVEKIT_FOLDER, 'room-service.json'), 'utf8'),
  ) as { url: string; apiKey: string; secret: string };
  const now = Math.floor(Date.now() / 1000);
  const part = (value: unknown) => Buffer.from(JSON.stringify(value)).toString('base64url');
  const unsigned = `${part({ alg: 'HS256', typ: 'JWT' })}.${part({
    iss: apiKey,
    sub: 'measure-calls',
    nbf: now - 5,
    exp: now + 60,
    video: { roomAdmin: true, room },
  })}`;
  return {
    url,
    token: `${unsigned}.${createHmac('sha256', secret).update(unsigned).digest('base64url')}`,
  };
}

/** The participants LiveKit holds in `room` now (none when the room does not exist). */
export async function liveKitParticipants(
  runDir: string,
  room: string,
): Promise<LiveKitParticipant[]> {
  const { url, token } = adminToken(runDir, room);
  const response = await fetch(`${url}/twirp/livekit.RoomService/ListParticipants`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({ room }),
    signal: AbortSignal.timeout(10_000),
  });
  if (response.status === 404) return [];
  if (!response.ok) throw new Error(`LiveKit ListParticipants: ${String(response.status)}`);
  type Raw = Record<string, unknown>;
  const str = (v: unknown) => (typeof v === 'string' ? v : '');
  const body = (await response.json()) as { participants?: Raw[] };
  return (body.participants ?? []).map((raw) => ({
    sid: str(raw.sid),
    identity: str(raw.identity),
    tracks: ((Array.isArray(raw.tracks) ? raw.tracks : []) as Raw[]).map((t) => ({
      source: str(t.source),
      muted: t.muted === true,
      layers: Array.isArray(t.layers) ? t.layers.length : 0,
    })),
  }));
}
