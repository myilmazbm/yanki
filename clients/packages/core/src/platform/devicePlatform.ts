import type { ClientPlatform } from '../ws/types.js';

/**
 * The value of the HTTP API's platform set (error reports, the loss audit, device registration) for
 * a `Hello.client.platform`. The two sets differ in one name: the desktop application is `desktop`
 * in `Hello` and `windows` here (docs/protocol.md, "Cihazlar ve web push (T15)").
 * A module of its own: a page's first load uses it without the HTTP helpers.
 */
export function devicePlatform(
  platform: ClientPlatform,
): Exclude<ClientPlatform, 'desktop'> | 'windows' {
  return platform === 'desktop' ? 'windows' : platform;
}
