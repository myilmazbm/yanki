// The rig's reader of LiveKit's log time (e2e/rig/livekit-log.ts), used by the web flow D10 and the
// desktop scenario call-crash to find when the media server closed a session. The lines are LiveKit
// 1.14.0's own, from a CI runner set to UTC and from a machine at +03:00, with made-up ids.
import { expect, test } from 'vitest';
import { liveKitLineTime } from '../../e2e/rig/livekit-log.ts';

const FIELDS =
  '{"room": "0193a2b4-0000-7000-8000-0000000000c1", "roomID": "RM_testroom0001", "participant": "0193a2b4-0000-7000-8000-0000000000b1", "participantID": "PA_testpart0001", "remote": false, "sendLeave": true, "reason": "PEER_CONNECTION_DISCONNECTED", "isExpectedToResume": false}';

const UTC_LINE = `2026-12-20T14:35:02.155Z\tINFO\tlivekit\trtc/participant.go:1666\tparticipant closing\t${FIELDS}`;
const OFFSET_LINE = `2026-12-20T17:35:02.155+0300\tINFO\tlivekit\trtc/participant.go:1666\tparticipant closing\t${FIELDS}`;

test('reads the zone as LiveKit writes it: Z on a UTC machine, a numeric offset elsewhere', () => {
  const at = Date.UTC(2026, 11, 20, 14, 35, 2, 155);
  expect(liveKitLineTime(UTC_LINE)).toBe(at);
  expect(liveKitLineTime(OFFSET_LINE)).toBe(at);
  expect(liveKitLineTime(OFFSET_LINE.replace('+0300', '+03:00'))).toBe(at);
  expect(liveKitLineTime(OFFSET_LINE.replace('17:35', '10:05').replace('+0300', '-0430'))).toBe(at);
});

test('a line that does not start with a time has none', () => {
  expect(liveKitLineTime(`job\t${UTC_LINE}`)).toBeUndefined();
  expect(liveKitLineTime('2026-12-20T14:35:02.155\tINFO\tlivekit')).toBeUndefined();
  expect(liveKitLineTime('')).toBeUndefined();
});
