// Reading the rig's LiveKit log (`livekit.log` in the run's media folder). Shared by the web flows
// (flows/calls-reconnect.flow.ts) and the desktop harness (apps/desktop/harness/call.ts), which
// imports the rig by path; kept free of Node imports so the web's unit tests can pin it
// (test/e2e-rig/livekit-log.test.ts).

/**
 * The leading time of a LiveKit log line: an ISO 8601 date and time with fractional seconds and a
 * zone. LiveKit's logger (zap's ISO 8601 encoder) writes the zone as `Z` on a machine set to UTC
 * (the CI runners) and as a numeric offset without a colon (`+0300`) elsewhere; an offset with a
 * colon is read too. Returns epoch milliseconds, or `undefined` when the line does not start with
 * such a time.
 */
export function liveKitLineTime(line: string): number | undefined {
  const stamp = /^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?)(Z|[+-]\d\d:?\d\d)(?=\s|$)/.exec(line);
  if (stamp === null) return undefined;
  const [, local = '', zone = ''] = stamp;
  // Date.parse reads `Z` and `+03:00`; `+0300` gets its colon.
  const offset = zone === 'Z' || zone.includes(':') ? zone : `${zone.slice(0, 3)}:${zone.slice(3)}`;
  const at = Date.parse(`${local}${offset}`);
  return Number.isNaN(at) ? undefined : at;
}
