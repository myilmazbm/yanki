import { describe, expect, it } from 'vitest';
import { parseArgs, UsageError, webSocketUrl } from '../src/args.js';

describe('signin-probe arguments', () => {
  it('reads every input from arguments or the environment', () => {
    const fromArgs = parseArgs(
      ['--url', 'https://node.test:8443/x', '--user', 'a@corp.example', '--end', 'signout'],
      {},
    );
    expect(fromArgs).toMatchObject({
      url: 'https://node.test:8443',
      user: 'a@corp.example',
      end: 'signout',
      waitMs: 300_000,
      passwordFromStdin: false,
    });

    const fromEnv = parseArgs(['--password-stdin'], {
      YANKI_PROBE_URL: 'https://node.test:8443',
      YANKI_PROBE_USER: 'a@corp.example',
      YANKI_PROBE_END: 'revoke',
      YANKI_PROBE_ADMIN_USER: 'admin@corp.example',
      YANKI_PROBE_REVOKE_URL: 'https://other.test:9443',
      YANKI_PROBE_WAIT_MS: '5000',
    });
    expect(fromEnv).toMatchObject({
      end: 'revoke',
      adminUser: 'admin@corp.example',
      revokeUrl: 'https://other.test:9443',
      waitMs: 5000,
      passwordFromStdin: true,
    });
  });

  it.each([
    ['--password', 'hunter2'],
    ['--password=hunter2'],
    ['--admin-password', 'hunter2'],
    ['--token', 'abc'],
  ])('refuses a password-like option and does not echo its value: %s', (...argv) => {
    const error = captured(() =>
      parseArgs(['--url', 'https://n.test', '--user', 'a@b.example', ...argv], {}),
    );
    expect(error).toBeInstanceOf(UsageError);
    expect(error.message).not.toContain('hunter2');
    expect(error.message).not.toContain('abc');
  });

  it('does not echo a stray positional value', () => {
    const error = captured(() => parseArgs(['hunter2'], {}));
    expect(error).toBeInstanceOf(UsageError);
    expect(error.message).not.toContain('hunter2');
  });

  it('needs an admin for --end revoke, and absolute http(s) URLs', () => {
    expect(() =>
      parseArgs(['--url', 'https://n.test', '--user', 'a@b.example', '--end', 'revoke'], {}),
    ).toThrow(UsageError);
    expect(() => parseArgs(['--url', 'ftp://n.test', '--user', 'a@b.example'], {})).toThrow(
      UsageError,
    );
    expect(() => parseArgs(['--user', 'a@b.example'], {})).toThrow(UsageError);
  });

  it('refuses http origins unless --allow-insecure-http is given', () => {
    const base = ['--user', 'a@b.example'];
    expect(() => parseArgs(['--url', 'http://n.test', ...base], {})).toThrow(UsageError);
    expect(() =>
      parseArgs(
        ['--url', 'https://n.test', '--revoke-url', 'http://m.test', '--end', 'revoke', ...base],
        { YANKI_PROBE_ADMIN_USER: 'admin@b.example' },
      ),
    ).toThrow(UsageError);
    expect(
      parseArgs(['--url', 'http://n.test', '--allow-insecure-http', ...base], {}),
    ).toMatchObject({ url: 'http://n.test', allowInsecureHttp: true });
    expect(
      parseArgs(['--url', 'http://n.test', ...base], { YANKI_PROBE_ALLOW_INSECURE_HTTP: '1' }),
    ).toMatchObject({ allowInsecureHttp: true });
  });

  it('derives the WebSocket endpoint from the origin', () => {
    expect(webSocketUrl('https://node.test:8443')).toBe('wss://node.test:8443/ws');
    expect(webSocketUrl('http://node.test:8080')).toBe('ws://node.test:8080/ws');
  });
});

function captured(action: () => unknown): Error {
  try {
    action();
  } catch (error) {
    return error as Error;
  }
  throw new Error('expected a UsageError');
}
