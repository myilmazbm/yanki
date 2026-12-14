// The pages of the media scenarios (harness/media.ts) and of the CI probe (media-probe.ts), served by servers.ts on two
// loopback origins: the pinned one (A) and another (B). Nothing here reads a frame's pixels, keeps a capture or plays
// sound: the shell runs with --mute-audio and fake devices.

/** The script every page and frame loads: `window.probe`. */
export const PROBE_JS = String.raw`(() => {
  const P = (window.probe = {});
  const err = (e) => ({ ok: false, name: e && e.name, message: String(e && e.message).slice(0, 200) });
  const describe = (stream) =>
    stream.getTracks().map((t) => {
      const s = t.getSettings();
      return { kind: t.kind, width: s.width, height: s.height, displaySurface: s.displaySurface };
    });
  // Camera and microphone: the tracks given (stopped at once), or the error.
  P.gum = async (c) => {
    try {
      const s = await navigator.mediaDevices.getUserMedia(c);
      const d = describe(s);
      s.getTracks().forEach((t) => t.stop());
      return { ok: true, tracks: d };
    } catch (e) {
      return err(e);
    }
  };
  // Asked and not awaited (a question WebView2 shows would hold the promise): the outcome lands in P.pending.
  P.gumLater = (c) => {
    P.pending = { state: 'waiting' };
    P.gum(c).then((r) => { P.pending = r; });
    return true;
  };
  // A screen capture: the tracks and how many frames arrived in holdMs; nothing is drawn or kept.
  P.gdm = async (options, holdMs) => {
    try {
      const s = await navigator.mediaDevices.getDisplayMedia(options);
      const d = describe(s);
      const v = document.createElement('video');
      v.muted = true;
      v.width = 64;
      v.srcObject = s;
      document.body.append(v);
      await v.play().catch(() => {});
      let frames = 0;
      const t0 = performance.now();
      await new Promise((done) => {
        const tick = () => {
          frames++;
          if (performance.now() - t0 < holdMs) v.requestVideoFrameCallback(tick);
          else done();
        };
        v.requestVideoFrameCallback(tick);
        setTimeout(done, holdMs + 3000);
      });
      s.getTracks().forEach((t) => t.stop());
      v.srcObject = null;
      v.remove();
      return { ok: true, tracks: d, frames, audio: s.getAudioTracks().length };
    } catch (e) {
      return err(e);
    }
  };
  // A frame answers its parent's questions (and passes a question on to its own frames: P.inFrame).
  window.addEventListener('message', async (m) => {
    const q = m.data;
    if (!q || typeof q.id !== 'number' || typeof q.fn !== 'string' || window.parent === window) return;
    const result = await P[q.fn](...(q.args || []));
    m.source.postMessage({ id: q.id, result }, '*');
  });
  let next = 1;
  P.inFrame = (frameId, fn, args) =>
    new Promise((done) => {
      const id = next++;
      const on = (m) => { if (m.data && m.data.id === id) { window.removeEventListener('message', on); done(m.data.result); } };
      window.addEventListener('message', on);
      document.getElementById(frameId).contentWindow.postMessage({ id, fn, args }, '*');
      setTimeout(() => done({ ok: false, name: 'harness-timeout' }), 20000);
    });
  // The bridge as the web application calls it (main frame only): a command's outcome, and the shell's call events,
  // recorded with the page's time (and on the console for the harness's observer). On "leave" the page sends its
  // beacon at once, as the web application leaves its call: the origin records when it arrived.
  P.invoke = async (cmd, args) => {
    try {
      return { ok: true, value: await window.__TAURI_INTERNALS__.invoke(cmd, args) };
    } catch (e) {
      return { ok: false, error: String(e) };
    }
  };
  P.calls = [];
  P.listenCalls = async () => {
    const I = window.__TAURI_INTERNALS__;
    const handler = I.transformCallback((e) => {
      const p = e.payload || {};
      const t = performance.timeOrigin + performance.now();
      P.calls.push({ ...p, t });
      if (p.action === 'leave') navigator.sendBeacon('/beacon/leave-' + p.reason, '');
      console.debug('YANKI-OBS ' + JSON.stringify({ name: 'call-' + p.action, t, vis: document.visibilityState, focus: document.hasFocus() }));
    });
    await I.invoke('plugin:event|listen', { event: 'desktop://call', target: { kind: 'Any' }, handler });
    return true;
  };
  P.frameReady = (frameId) => {
    const f = document.getElementById(frameId);
    try { return !!(f && f.contentWindow && f.contentWindow.probe); } catch { return 'cross-origin'; }
  };
})();`;

const ALLOW = 'camera; microphone; display-capture';

/**
 * The pinned origin's page: a same-origin frame (`same`), a frame of origin B (`other`) and a same-origin frame that
 * holds a frame of origin B (`nest`, its frame `inner`), every one allowed camera, microphone and display capture.
 */
export function mainPage(otherOrigin: string): string {
  return `<!doctype html><html><head><meta charset="utf-8"><title>media</title></head><body>
<iframe id="same" src="/frame.html" allow="${ALLOW}" width="80" height="40"></iframe>
<iframe id="other" src="${otherOrigin}/frame.html" allow="${ALLOW}" width="80" height="40"></iframe>
<iframe id="nest" src="/nest.html" allow="${ALLOW}" width="120" height="60"></iframe>
<script src="/probe.js"></script></body></html>`;
}

/** A same-origin frame holding a frame of origin B (`inner`). */
export function nestPage(otherOrigin: string): string {
  return `<!doctype html><html><head><meta charset="utf-8"></head><body>
<iframe id="inner" src="${otherOrigin}/frame.html" allow="${ALLOW}" width="80" height="40"></iframe>
<script src="/probe.js"></script></body></html>`;
}

export const FRAME_PAGE = `<!doctype html><html><head><meta charset="utf-8"></head><body><script src="/probe.js"></script></body></html>`;
