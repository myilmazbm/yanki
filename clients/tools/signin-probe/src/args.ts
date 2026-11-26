/** How the probe ends the session after `Welcome`. */
export type EndMode = 'wait' | 'revoke' | 'signout';

/** Parsed probe settings. Passwords are never part of this: they come from the environment or stdin. */
export interface ProbeSettings {
  /** Node origin for sign-in and the WebSocket, e.g. `https://node.corp.example:8443`. */
  url: string;
  /** UPN for the LDAP form. */
  user: string;
  /** Read the user's password from the first line of stdin instead of `YANKI_PROBE_PASSWORD`. */
  passwordFromStdin: boolean;
  /** PEM file of a CA (or self-signed certificate) to trust in addition to the system store. */
  caFile: string | undefined;
  end: EndMode;
  /** `revoke`: node that receives the admin request (another node for the two-node variant). */
  revokeUrl: string | undefined;
  /** `revoke`: UPN of an org_admin, signed in over the LDAP form on `revokeUrl`. */
  adminUser: string | undefined;
  /** How long to wait for the server to end the session after `Welcome`. */
  waitMs: number;
  /** How long to wait for `Welcome`. */
  welcomeTimeoutMs: number;
  /** Delay between `Welcome` and the revoke or sign-out, so the session is settled on every node. */
  settleMs: number;
  /** Accept `http://` for `--url` and `--revoke-url`: the passwords then cross the network in clear text. */
  allowInsecureHttp: boolean;
}

/** Usage problem; the message names the parameter, never a value. */
export class UsageError extends Error {
  override readonly name = 'UsageError';
}

export const USAGE = `Usage: yanki-signin-probe --url <https://node:port> --user <upn> [options]

Signs in over the LDAP form, connects the @yanki/core WebSocket client with the token and
prints one JSON object per line: signedIn, welcome, [revoked | signedOut], closed, result.

Options (each also as an environment variable):
  --url <origin>          YANKI_PROBE_URL          node origin (https)
  --user <upn>            YANKI_PROBE_USER         user principal name
  --password-stdin                                 read the password from stdin (first line)
                          YANKI_PROBE_PASSWORD     otherwise the password comes from here
  --ca-file <pem>         YANKI_PROBE_CA_FILE      extra trusted certificate (PEM)
  --end wait|revoke|signout  YANKI_PROBE_END       default wait (the server ends the session)
  --revoke-url <origin>   YANKI_PROBE_REVOKE_URL   node for the admin request (default --url)
  --admin-user <upn>      YANKI_PROBE_ADMIN_USER   org_admin for --end revoke;
                          YANKI_PROBE_ADMIN_PASSWORD  its password (environment only)
  --wait-ms <n>           YANKI_PROBE_WAIT_MS      wait for the close (default 300000)
  --welcome-timeout-ms <n> YANKI_PROBE_WELCOME_TIMEOUT_MS  (default 15000)
  --settle-ms <n>         YANKI_PROBE_SETTLE_MS    pause before revoke/sign-out (default 1000)
  --allow-insecure-http   YANKI_PROBE_ALLOW_INSECURE_HTTP=1  accept http:// origins (a lab node
                          with the plain-HTTP exception); passwords then travel in clear text

A password is never accepted as an argument and never printed.
Exit code: 0 the server closed with 1008 and UNAUTHENTICATED, 1 anything else, 2 usage.`;

const FLAGS: Record<string, { env: string; key: keyof ProbeSettings; kind: 'string' | 'int' }> = {
  '--url': { env: 'YANKI_PROBE_URL', key: 'url', kind: 'string' },
  '--user': { env: 'YANKI_PROBE_USER', key: 'user', kind: 'string' },
  '--ca-file': { env: 'YANKI_PROBE_CA_FILE', key: 'caFile', kind: 'string' },
  '--end': { env: 'YANKI_PROBE_END', key: 'end', kind: 'string' },
  '--revoke-url': { env: 'YANKI_PROBE_REVOKE_URL', key: 'revokeUrl', kind: 'string' },
  '--admin-user': { env: 'YANKI_PROBE_ADMIN_USER', key: 'adminUser', kind: 'string' },
  '--wait-ms': { env: 'YANKI_PROBE_WAIT_MS', key: 'waitMs', kind: 'int' },
  '--welcome-timeout-ms': {
    env: 'YANKI_PROBE_WELCOME_TIMEOUT_MS',
    key: 'welcomeTimeoutMs',
    kind: 'int',
  },
  '--settle-ms': { env: 'YANKI_PROBE_SETTLE_MS', key: 'settleMs', kind: 'int' },
};

/**
 * Reads the settings from arguments, falling back to the environment. Any argument that looks
 * like a password is refused outright, so a password can never end up in a process list.
 *
 * @throws {UsageError} for a missing, unknown or malformed parameter.
 */
export function parseArgs(
  argv: readonly string[],
  env: Readonly<Record<string, string | undefined>>,
): ProbeSettings {
  const raw = new Map<keyof ProbeSettings, string>();
  for (const spec of Object.values(FLAGS)) {
    const value = env[spec.env];
    if (value !== undefined && value !== '') raw.set(spec.key, value);
  }

  let passwordFromStdin = false;
  let allowInsecureHttp = env.YANKI_PROBE_ALLOW_INSECURE_HTTP === '1';
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i] ?? '';
    // Never echo anything that is not a flag name: it could be a mistyped password.
    if (!arg.startsWith('--')) {
      throw new UsageError(`Unexpected argument at position ${(i + 1).toString()} (not shown).`);
    }
    const name = arg.split('=')[0] ?? '';
    if (arg === '--password-stdin') {
      passwordFromStdin = true;
      continue;
    }
    if (arg === '--allow-insecure-http') {
      allowInsecureHttp = true;
      continue;
    }
    if (/pass|secret|token|cred/i.test(name)) {
      throw new UsageError(
        `${name} is not accepted: passwords come only from the environment or stdin.`,
      );
    }
    const spec = FLAGS[arg];
    if (spec === undefined) throw new UsageError(`Unknown option ${name}.`);
    const value = argv[i + 1];
    if (value === undefined || value.startsWith('--'))
      throw new UsageError(`${arg} needs a value.`);
    raw.set(spec.key, value);
    i++;
  }

  const url = origin(required(raw, 'url', '--url'), '--url', allowInsecureHttp);
  const end = raw.get('end') ?? 'wait';
  if (end !== 'wait' && end !== 'revoke' && end !== 'signout') {
    throw new UsageError('--end must be wait, revoke or signout.');
  }
  const revokeUrlText = raw.get('revokeUrl');
  const settings: ProbeSettings = {
    url,
    user: required(raw, 'user', '--user'),
    passwordFromStdin,
    caFile: raw.get('caFile'),
    end,
    revokeUrl:
      revokeUrlText === undefined
        ? undefined
        : origin(revokeUrlText, '--revoke-url', allowInsecureHttp),
    adminUser: raw.get('adminUser'),
    waitMs: integer(raw.get('waitMs'), 300_000, '--wait-ms'),
    welcomeTimeoutMs: integer(raw.get('welcomeTimeoutMs'), 15_000, '--welcome-timeout-ms'),
    settleMs: integer(raw.get('settleMs'), 1_000, '--settle-ms'),
    allowInsecureHttp,
  };
  if (settings.end === 'revoke' && settings.adminUser === undefined) {
    throw new UsageError('--end revoke needs --admin-user (and YANKI_PROBE_ADMIN_PASSWORD).');
  }
  return settings;
}

/** `wss://host:port/ws` for an `https://host:port` origin. */
export function webSocketUrl(nodeOrigin: string): string {
  return `${nodeOrigin.replace(/^http/i, 'ws')}/ws`;
}

function required(
  raw: Map<keyof ProbeSettings, string>,
  key: keyof ProbeSettings,
  flag: string,
): string {
  const value = raw.get(key);
  if (value === undefined) throw new UsageError(`${flag} is required.`);
  return value;
}

function origin(text: string, flag: string, allowHttp: boolean): string {
  let parsed: URL;
  try {
    parsed = new URL(text);
  } catch {
    throw new UsageError(`${flag} must be an absolute URL.`);
  }
  if (parsed.protocol === 'http:' && !allowHttp) {
    throw new UsageError(
      `${flag} is http, so passwords would travel in clear text: use https, or --allow-insecure-http for a lab node.`,
    );
  }
  if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') {
    throw new UsageError(`${flag} must be an https URL.`);
  }
  return parsed.origin;
}

function integer(text: string | undefined, fallback: number, flag: string): number {
  if (text === undefined) return fallback;
  if (!/^\d+$/.test(text)) throw new UsageError(`${flag} must be a whole number of milliseconds.`);
  return Number.parseInt(text, 10);
}
