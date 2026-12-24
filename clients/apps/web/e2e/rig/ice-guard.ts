// The media part stays on this machine: no page of a flow or of the desktop harness may be given an
// ICE server beyond loopback (m5-rig-own-ice). A LiveKit started without STUN servers of its own and
// without its UDP TURN tells every joining client to ask public STUN servers for its address; the
// rig's configuration names a loopback one instead (rig/media.ts, `liveKitConfig`), and this reads
// what the page's peer connections really hold, so the servers' defaults cannot come back unseen.
import type { BrowserContext } from '@playwright/test';

/** `stun:`, `turn:` or `turns:` at a loopback address. */
const LOOPBACK_ICE_SERVER = /^(stun|turns?):(127(\.\d{1,3}){3}|\[::1\]|localhost)(:\d+)?(\?|$)/i;

/** The ICE servers of `urls` beyond loopback, each once (an empty list is the only good answer). */
export function outsideIceServers(urls: readonly string[]): string[] {
  return [...new Set(urls)].filter((url) => !LOOPBACK_ICE_SERVER.test(url));
}

/**
 * Adds to `seen` the ICE servers of every peer connection the context's documents make from now on,
 * as the browser holds them (`getConfiguration`): when a description is set, which is before the
 * connection gathers a candidate, and after a later `setConfiguration`. Nothing is changed. A
 * document whose Playwright connection was detached meanwhile (the desktop harness, tray) reports
 * nothing and works on.
 */
export async function watchIceServers(context: BrowserContext, seen: string[]): Promise<void> {
  await context.exposeBinding('__yankiE2eIceServers', (_source, urls: string[]) => {
    seen.push(...urls);
  });
  await context.addInitScript(() => {
    const peer = (window as { RTCPeerConnection?: typeof RTCPeerConnection }).RTCPeerConnection;
    if (peer === undefined) return;
    const report = (connection: RTCPeerConnection) => {
      try {
        const urls = (connection.getConfiguration().iceServers ?? []).flatMap((s) => s.urls);
        const kept = window as { __yankiE2eIceServers?: (urls: string[]) => Promise<void> };
        if (urls.length > 0) void kept.__yankiE2eIceServers?.(urls).catch(() => undefined);
      } catch {
        // The binding is gone (a detached document): the page must not notice.
      }
    };
    const prototype = peer.prototype as unknown as Record<
      string,
      (this: RTCPeerConnection, ...args: unknown[]) => unknown
    >;
    for (const name of ['setLocalDescription', 'setRemoteDescription', 'setConfiguration']) {
      const original = prototype[name];
      if (original === undefined) continue;
      prototype[name] = function (...args) {
        if (name !== 'setConfiguration') report(this);
        const result = original.apply(this, args);
        if (name === 'setConfiguration') report(this);
        return result;
      };
    }
  });
}
