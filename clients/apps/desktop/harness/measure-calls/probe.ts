// The page side of the call measurements (docs/m5-plan.md section 6, exit lines 2, 3, 5 and 6): what a page itself
// says about its media, and the decision "first decoded sound / picture" made from that. Nothing here starts a browser
// or knows how the page is reached: the script goes into a page by whatever connection the caller has (Playwright's
// addInitScript and evaluate here; a raw DevTools `Page.addScriptToEvaluateOnNewDocument` and `Runtime.evaluate` on a
// lab machine), and the readings come back as plain JSON. Times are the page's own clock as milliseconds since the
// epoch (`performance.timeOrigin + performance.now()`): two pages on one machine share it; between two machines the
// caller measures the offset and passes it to `setupOf`.
//
// What it records, only while armed (`__yankiFirst.arm()`; one arm per call):
// - the call requests the page sends, when `fetch` is called (before the request leaves the page): the invite
//   (POST /api/v1/conversations/{id}/calls) and the accept (POST /api/v1/calls/{id}/accept);
// - when the incoming call's box (`[data-incoming-call]`) is first in the document (the ring shown);
// - when the page asks for a camera (getUserMedia with video);
// - from the page's peer connections' statistics, read every POLL_MS after the previous read finished: the first read
//   in which received audio has decoded samples that are not concealment (`totalSamplesReceived - concealedSamples >
//   0`) and the first read in which received video has decoded frames (`framesDecoded > 0`). The time written is when
//   that read finished (an upper bound); the read before it finished at `...Before` (a lower bound). The largest gap
//   between two reads is kept, so a throttled page shows;
// - after the first decoded picture frame, for FROZEN_WINDOW_MS more: the longest stretch without a new decoded frame
//   (`frozen`).

/** The statistics are read this long after the previous read finished. */
export const POLL_MS = 50;
/**
 * After the first decoded picture frame the statistics are read on for this long, and the longest stretch in which the
 * decoded frame count did not grow is kept (`frozen`): a picture that froze right after its first frame.
 */
export const FROZEN_WINDOW_MS = 3000;
/** A call whose `frozen` is at least this long counts as one whose picture froze after its first frame. */
export const FROZEN_MS = 500;
/** The page keeps this many device events (`__yankiFirst.devices()`): two calls' worth. */
export const DEVICE_LOG = 60;

/** The script, put into every document before the application's own script. Idempotent. */
export const PROBE_SCRIPT = `(() => {
  if (window.__yankiFirst) return;
  const now = () => performance.timeOrigin + performance.now();
  const pcs = new Set();
  const streams = {};
  const P = RTCPeerConnection.prototype;
  for (const m of ['setLocalDescription', 'setRemoteDescription']) {
    const original = P[m];
    P[m] = function (...args) {
      if (!pcs.has(this)) {
        pcs.add(this);
        this.addEventListener('track', (e) => { const s = e.streams[0]; if (s) streams[e.track.id] = s.id; });
      }
      return original.apply(this, args);
    };
  }
  let s = null;
  const blank = () => ({ armedAt: now(), invite: null, inviteAnswered: null, accept: null, ring: null, camera: null, firstAudio: null,
    firstAudioBefore: null, firstVideo: null, firstVideoBefore: null, reads: 0, maxGap: 0, lastRead: null, frozen: null,
    grewAt: null, frames: 0 });
  const originalFetch = window.fetch.bind(window);
  window.fetch = (input, init) => {
    if (s !== null) {
      const method = ((init && init.method) || (input && input.method) || 'GET').toUpperCase();
      const url = typeof input === 'string' ? input : (input && input.url) || String(input);
      const path = new URL(url, location.href).pathname;
      if (method === 'POST' && /^\\/api\\/v1\\/conversations\\/[^/]+\\/calls$/.test(path) && s.invite === null) {
        s.invite = now();
        const mine = s;
        return originalFetch(input, init).then((r) => { mine.inviteAnswered = now(); return r; });
      }
      if (method === 'POST' && /^\\/api\\/v1\\/calls\\/[^/]+\\/accept$/.test(path) && s.accept === null) s.accept = now();
    }
    return originalFetch(input, init);
  };
  // The page's devices, whether armed or not (the end of the previous call is in it): the last DEVICE_LOG events of
  // getUserMedia (asked, given, refused with the browser's own error), and of every track it gave or a clone of one
  // (stopped, by which code; ended; muted and unmuted by its source). Track ids are cut to 8 characters.
  const devlog = [];
  const note = (e) => { e.t = Math.round(now()); devlog.push(e); if (devlog.length > ${String(DEVICE_LOG)}) devlog.shift(); };
  const short = (id) => String(id).slice(0, 8);
  const caller = () => (new Error().stack || '').split('\\n').slice(3, 9).map((l) => l.trim().replace(/^at /, '')
    .replace(/https?:\\/\\/[^/]+/, '')).join(' < ');
  const watchTrack = (tr) => {
    for (const ev of ['ended', 'mute', 'unmute'])
      tr.addEventListener(ev, () => note({ ev: 'track-' + ev, kind: tr.kind, id: short(tr.id), state: tr.readyState }));
  };
  const T = MediaStreamTrack.prototype;
  const originalStop = T.stop;
  T.stop = function () { note({ ev: 'stop', kind: this.kind, id: short(this.id), state: this.readyState, by: caller() }); return originalStop.call(this); };
  const originalClone = T.clone;
  T.clone = function () { const c = originalClone.call(this); watchTrack(c); note({ ev: 'clone', kind: this.kind, id: short(this.id), to: short(c.id) }); return c; };
  const devices = navigator.mediaDevices;
  if (devices) {
    const gum = devices.getUserMedia.bind(devices);
    devices.getUserMedia = (c) => {
      if (s !== null && c && c.video && s.camera === null) s.camera = now();
      const kinds = (c && c.audio ? 'a' : '') + (c && c.video ? 'v' : '');
      note({ ev: 'gum', kinds });
      return gum(c).then((stream) => {
        for (const tr of stream.getTracks()) watchTrack(tr);
        note({ ev: 'gum-ok', kinds, tracks: stream.getTracks().map((tr) => tr.kind + ':' + short(tr.id) + ':' + tr.readyState).join(' ') });
        return stream;
      }, (e) => {
        note({ ev: 'gum-error', kinds, name: e && e.name, message: String(e && e.message).slice(0, 200) });
        throw e;
      });
    };
  }
  new MutationObserver(() => {
    if (s !== null && s.ring === null && document.querySelector('[data-incoming-call]')) s.ring = now();
  }).observe(document, { childList: true, subtree: true });
  const totals = async () => {
    const t = { audioSamples: 0, audioPackets: 0, videoFrames: 0 };
    for (const pc of [...pcs]) {
      if (pc.connectionState === 'closed') { pcs.delete(pc); continue; }
      let report;
      try { report = await pc.getStats(); } catch { continue; }
      report.forEach((x) => {
        if (x.type !== 'inbound-rtp') return;
        if (x.kind === 'audio') {
          t.audioSamples += (x.totalSamplesReceived || 0) - (x.concealedSamples || 0);
          t.audioPackets += x.packetsReceived || 0;
        }
        if (x.kind === 'video') t.videoFrames += x.framesDecoded || 0;
      });
    }
    return t;
  };
  let timer = null;
  let watched = null;
  const poll = async () => {
    const mine = s;
    if (mine === null) return;
    const t = await totals();
    const at = now();
    if (s !== mine) return;
    if (mine.lastRead !== null) mine.maxGap = Math.max(mine.maxGap, at - mine.lastRead);
    if (mine.firstAudio === null && t.audioSamples > 0 && t.audioPackets > 0) { mine.firstAudio = at; mine.firstAudioBefore = mine.lastRead; }
    if (mine.firstVideo === null && t.videoFrames > 0) { mine.firstVideo = at; mine.firstVideoBefore = mine.lastRead; mine.frozen = 0; mine.grewAt = at; mine.frames = t.videoFrames; }
    else if (mine.firstVideo !== null && at - mine.firstVideo <= ${String(FROZEN_WINDOW_MS)}) {
      if (t.videoFrames > mine.frames) { mine.frozen = Math.max(mine.frozen, at - mine.grewAt); mine.grewAt = at; mine.frames = t.videoFrames; }
      else mine.frozen = Math.max(mine.frozen, at - mine.grewAt);
    }
    mine.lastRead = at;
    mine.reads += 1;
    const watching = mine.firstVideo !== null && at - mine.firstVideo < ${String(FROZEN_WINDOW_MS)};
    if (mine.firstAudio === null || mine.firstVideo === null || watching) timer = setTimeout(poll, ${String(POLL_MS)});
  };
  // Per-stream statistics for the meeting (health of what a page sends, what it receives from whom).
  const streamStats = async () => {
    const out = { inbound: [], outbound: [], sourceFps: 0 };
    for (const pc of [...pcs]) {
      if (pc.connectionState === 'closed') { pcs.delete(pc); continue; }
      let report;
      try { report = await pc.getStats(); } catch { continue; }
      // A sent track is a screen when its settings name a display surface; a camera otherwise.
      const screens = new Set(pc.getSenders().filter((x) => x.track && x.track.getSettings().displaySurface)
        .map((x) => x.track.id));
      const sourceOf = (x) => {
        const m = x.mediaSourceId ? report.get(x.mediaSourceId) : undefined;
        return m && screens.has(m.trackIdentifier) ? 'screen' : 'camera';
      };
      report.forEach((x) => {
        if (x.type === 'inbound-rtp') {
          const stream = streams[x.trackIdentifier] || '';
          out.inbound.push({ id: x.id, kind: x.kind, participant: stream.split('|')[0] || '', bytes: x.bytesReceived || 0,
            frames: x.framesDecoded || 0, width: x.frameWidth || 0, height: x.frameHeight || 0,
            samples: (x.totalSamplesReceived || 0) - (x.concealedSamples || 0) });
        }
        if (x.type === 'media-source' && x.kind === 'video' && !screens.has(x.trackIdentifier))
          out.sourceFps = Math.max(out.sourceFps, x.framesPerSecond || 0);
        if (x.type === 'outbound-rtp') {
          const d = x.qualityLimitationDurations || {};
          out.outbound.push({ kind: x.kind, source: x.kind === 'video' ? sourceOf(x) : 'microphone', rid: x.rid || '', active: x.active !== false, ssrc: x.ssrc,
            frames: x.framesEncoded || 0, packets: x.packetsSent || 0, bytes: x.bytesSent || 0,
            width: x.frameWidth || 0, height: x.frameHeight || 0, fps: x.framesPerSecond || 0,
            limitation: x.qualityLimitationReason || 'none', cpuSeconds: d.cpu || 0 });
        }
      });
    }
    out.at = now();
    return out;
  };
  window.__yankiFirst = {
    arm() { if (timer !== null) clearTimeout(timer); s = blank(); timer = setTimeout(poll, 0); return s.armedAt; },
    read() { return s === null ? null : { ...s }; },
    disarm() { if (timer !== null) clearTimeout(timer); timer = null; s = null; },
    streams: streamStats,
    devices() { return devlog.slice(); },
    // The same longest stretch without a new decoded frame, over FROZEN_WINDOW_MS from now (a diagnostic trial's
    // moment, calls.ts MEASURE_CALLEE_CAMERA_AT); read with watched().
    watch() {
      const w = { from: now(), frozen: 0, grewAt: null, frames: 0, done: false };
      watched = w;
      const step = async () => {
        if (watched !== w) return;
        const t = await totals();
        const at = now();
        if (w.grewAt === null) { w.grewAt = at; w.frames = t.videoFrames; }
        else if (t.videoFrames > w.frames) { w.frozen = Math.max(w.frozen, at - w.grewAt); w.grewAt = at; w.frames = t.videoFrames; }
        else w.frozen = Math.max(w.frozen, at - w.grewAt);
        if (at - w.from < ${String(FROZEN_WINDOW_MS)}) setTimeout(step, ${String(POLL_MS)}); else w.done = true;
      };
      void step();
      return w.from;
    },
    watched() { return watched === null ? null : { from: watched.from, frozen: watched.frozen, done: watched.done }; },
  };
})();`;

/** What a page recorded for one call (`__yankiFirst.read()`). Times in ms since the epoch, null when not seen. */
export interface ProbeRead {
  readonly armedAt: number;
  readonly invite: number | null;
  /** The invite's answer reached the caller's page. */
  readonly inviteAnswered: number | null;
  readonly accept: number | null;
  readonly ring: number | null;
  readonly camera: number | null;
  readonly firstAudio: number | null;
  readonly firstAudioBefore: number | null;
  readonly firstVideo: number | null;
  readonly firstVideoBefore: number | null;
  readonly reads: number;
  readonly maxGap: number;
  /**
   * The longest stretch (ms, between reads) without a new decoded picture frame in the FROZEN_WINDOW_MS after the
   * first one; it is final only once that window has passed. Null before the first frame.
   */
  readonly frozen: number | null;
}

/** One received stream as the page's statistics give it (`__yankiFirst.streams()`). */
export interface InboundStream {
  /** The statistic's id (one per received stream). */
  readonly id: string;
  readonly kind: 'audio' | 'video';
  /** LiveKit's participant sid of the sender (`''` when unknown). */
  readonly participant: string;
  readonly bytes: number;
  readonly frames: number;
  readonly width: number;
  readonly height: number;
  readonly samples: number;
}

/** One sent stream (a simulcast layer is one stream with its `rid`). */
export interface OutboundStream {
  readonly kind: 'audio' | 'video';
  /** What the stream carries: the camera, a shared screen, or the microphone. */
  readonly source: 'camera' | 'screen' | 'microphone';
  readonly rid: string;
  readonly active: boolean;
  readonly ssrc: number;
  readonly frames: number;
  readonly packets: number;
  readonly bytes: number;
  readonly width: number;
  readonly height: number;
  readonly fps: number;
  readonly limitation: string;
  readonly cpuSeconds: number;
}

export interface StreamStats {
  readonly at: number;
  /** The frame rate of the camera the page sends (its camera's \`media-source\` statistic; 0 when it sends none). */
  readonly sourceFps: number;
  readonly inbound: readonly InboundStream[];
  readonly outbound: readonly OutboundStream[];
}

/** Expressions to evaluate in the page (any connection that returns a value by JSON). */
export const PROBE = {
  arm: 'window.__yankiFirst.arm()',
  read: 'window.__yankiFirst.read()',
  disarm: 'window.__yankiFirst.disarm()',
  streams: 'window.__yankiFirst.streams()',
  devices: 'window.__yankiFirst.devices()',
  watch: 'window.__yankiFirst.watch()',
  watched: 'window.__yankiFirst.watched()',
} as const;

/** Both media kinds were decoded (the probe stops reading then). */
export const decodedBoth = (r: ProbeRead | null): boolean =>
  typeof r?.firstAudio === 'number' && typeof r.firstVideo === 'number';

export interface SetupTimes {
  /** Accept leaving the callee's page to the first decoded sound: at the caller, at the callee, the later of the two. */
  readonly audio: { readonly caller: number; readonly callee: number; readonly both: number };
  /** The same for the first decoded picture frame. */
  readonly video: { readonly caller: number; readonly callee: number; readonly both: number };
  /** The invite leaving the caller's page to the ring shown on the callee's device. */
  readonly ring: number | null;
  /** The accept to the callee's page asking for its camera (the rig's press; P40 c joins with the camera off). */
  readonly calleeCamera: number | null;
  /** The largest gap between two statistics reads on either side (the time's resolution in this call). */
  readonly maxReadGap: number;
}

/**
 * The set-up times of one call from the two pages' readings. `ringShownAt` replaces the callee page's own ring time
 * when the ring is not the page's (the desktop shell's notification, from its own log); it is in the callee's clock,
 * like every other callee time. `calleeOffset` is the callee's clock minus the caller's (measured by the caller; 0 on
 * one machine): it is subtracted from every callee time, `ringShownAt` included, to put it on the caller's clock. Null
 * when the accept or a first frame is missing.
 */
export function setupOf(
  caller: ProbeRead,
  callee: ProbeRead,
  options: { readonly ringShownAt?: number; readonly calleeOffset?: number } = {},
): SetupTimes | null {
  const off = options.calleeOffset ?? 0;
  const at = (v: number | null): number | null => (v === null ? null : v - off);
  const accept = at(callee.accept);
  const ca = caller.firstAudio;
  const cv = caller.firstVideo;
  const ea = at(callee.firstAudio);
  const ev = at(callee.firstVideo);
  if (accept === null || ca === null || cv === null || ea === null || ev === null) return null;
  const ms = (v: number) => Math.round(v);
  const ring = options.ringShownAt !== undefined ? options.ringShownAt - off : at(callee.ring);
  const camera = at(callee.camera);
  return {
    audio: {
      caller: ms(ca - accept),
      callee: ms(ea - accept),
      both: ms(Math.max(ca, ea) - accept),
    },
    video: {
      caller: ms(cv - accept),
      callee: ms(ev - accept),
      both: ms(Math.max(cv, ev) - accept),
    },
    ring: ring === null || caller.invite === null ? null : ms(ring - caller.invite),
    calleeCamera: camera === null ? null : ms(camera - accept),
    maxReadGap: ms(Math.max(caller.maxGap, callee.maxGap)),
  };
}

/** p50, p95 and the worst of `values` (nearest rank). */
export function percentiles(values: readonly number[]): {
  n: number;
  p50: number;
  p95: number;
  worst: number;
} {
  const sorted = [...values].sort((a, b) => a - b);
  const rank = (p: number) => sorted[Math.max(0, Math.ceil(p * sorted.length) - 1)] ?? Number.NaN;
  return { n: sorted.length, p50: rank(0.5), p95: rank(0.95), worst: sorted.at(-1) ?? Number.NaN };
}
