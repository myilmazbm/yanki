// Devices of a call: the person's remembered choice (per browser profile, ids only), the lists the
// browser gives, and what a refused or failed device means in words a person can act on
// (docs/m5-plan.md T13; docs/spike-shell-media.md: how Windows' privacy setting looks to a page).

/** The kinds a person chooses. */
export type DeviceKind = 'microphone' | 'camera' | 'speaker';

export interface DeviceOption {
  readonly id: string;
  readonly label: string;
}

/**
 * Whether the browser shows a kind's devices: only with `granted` does an empty list mean that
 * there is none. `waiting`: not allowed yet (nobody has asked, or the browser does not say). The
 * speakers are shown with the microphone's permission.
 */
export type DeviceAccess = 'granted' | 'waiting' | 'denied';

export type DeviceLists = Readonly<Record<DeviceKind, readonly DeviceOption[]>> & {
  readonly access: Readonly<Record<DeviceKind, DeviceAccess>>;
};

/**
 * Why a microphone or camera could not be used:
 * - `denied`: the browser's permission was refused (the person changes it in the site's settings);
 * - `system`: the browser allowed it, but Windows (its privacy setting) or the desktop
 *   application's administrator did not;
 * - `in-use`: the device could not be started: another program holds it, or Windows' privacy
 *   setting blocks it (Chromium reports both alike);
 * - `none`: no such device;
 * - `failed`: anything else.
 */
export type DeviceProblem = 'denied' | 'system' | 'in-use' | 'none' | 'failed';

/** What the person chose, remembered in this browser profile; ids only. */
export interface DevicePrefs {
  readonly microphone?: string;
  readonly camera?: string;
  readonly speaker?: string;
  /** Join with the camera on. */
  readonly cameraOn: boolean;
  /** Show the check before a meeting or a joined call (the person can turn it off). */
  readonly check: boolean;
}

/**
 * The `localStorage` key of the choice. Ids only: a browser's device ids are already scoped to
 * the site and reset when the person clears its data. `check` is the person's switch for the check
 * before a meeting or a live call joined from the band; a call that rang (started with "call", or
 * answered) never waits for it and starts with the camera off (docs/m5-plan.md P40 c), so an
 * answered call is measured as shipped, with no setting here.
 */
export const DEVICE_PREFS_KEY = 'yanki.call.devices';

const DEFAULT_PREFS: DevicePrefs = { cameraOn: false, check: true };

const idOf = (value: unknown): string | undefined =>
  typeof value === 'string' && value !== '' && value.length <= 512 ? value : undefined;

export function readDevicePrefs(): DevicePrefs {
  try {
    const raw = window.localStorage.getItem(DEVICE_PREFS_KEY);
    if (raw === null) return DEFAULT_PREFS;
    const parsed = JSON.parse(raw) as Record<string, unknown> | null;
    if (typeof parsed !== 'object' || parsed === null) return DEFAULT_PREFS;
    const microphone = idOf(parsed.microphone);
    const camera = idOf(parsed.camera);
    const speaker = idOf(parsed.speaker);
    return {
      ...(microphone === undefined ? {} : { microphone }),
      ...(camera === undefined ? {} : { camera }),
      ...(speaker === undefined ? {} : { speaker }),
      cameraOn: parsed.cameraOn === true,
      check: parsed.check !== false,
    };
  } catch {
    return DEFAULT_PREFS;
  }
}

export function writeDevicePrefs(change: Partial<DevicePrefs>): DevicePrefs {
  const next = { ...readDevicePrefs(), ...change };
  try {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify(next));
  } catch {
    // Storage refused (private mode, blocked site data): the choice lasts this call only.
  }
  return next;
}

const KINDS: Readonly<Record<MediaDeviceKind, DeviceKind>> = {
  audioinput: 'microphone',
  videoinput: 'camera',
  audiooutput: 'speaker',
};

/** Before the browser was asked. */
export const NO_DEVICES: DeviceLists = {
  microphone: [],
  camera: [],
  speaker: [],
  access: { microphone: 'waiting', camera: 'waiting', speaker: 'waiting' },
};

/**
 * The browser's devices by kind. Before a kind is allowed Edge and Chrome list one entry of it
 * without id and label when there is such a device, and none when there is not.
 */
export async function listDevices(): Promise<DeviceLists> {
  const media = navigator.mediaDevices as MediaDevices | undefined;
  if (media?.enumerateDevices === undefined) return NO_DEVICES;
  // The permissions first: one given in between must not make a list read before it look empty.
  const [microphone, camera] = await Promise.all([
    permissionOf('microphone'),
    permissionOf('camera'),
  ]);
  const accessOf = (state: PermissionState | undefined): DeviceAccess =>
    state === undefined || state === 'prompt' ? 'waiting' : state;
  const access = {
    microphone: accessOf(microphone),
    camera: accessOf(camera),
    speaker: accessOf(microphone),
  };
  const found = await media.enumerateDevices().catch(() => []);
  const lists: Record<DeviceKind, DeviceOption[]> = { microphone: [], camera: [], speaker: [] };
  for (const device of found) {
    const kind = KINDS[device.kind];
    // Chromium lists "default" and "communications" next to the real devices; the remembered id is
    // one of those as well, so they stay. A device without an id is there, but not shown yet.
    if (device.deviceId === '') {
      if (access[kind] === 'granted') access[kind] = 'waiting';
      continue;
    }
    if (!lists[kind].some((d) => d.id === device.deviceId))
      lists[kind].push({ id: device.deviceId, label: device.label });
  }
  return { ...lists, access };
}

/** The output can be chosen (`setSinkId`; Chromium and WebView2). */
export function speakerChoice(): boolean {
  return typeof HTMLMediaElement !== 'undefined' && 'setSinkId' in HTMLMediaElement.prototype;
}

/** The remembered device if it is still there; otherwise the browser's default (`undefined`). */
export function presentDevice(
  devices: readonly DeviceOption[],
  remembered: string | undefined,
): string | undefined {
  return remembered !== undefined && devices.some((d) => d.id === remembered)
    ? remembered
    : undefined;
}

/**
 * What a failed `getUserMedia` means. `permission` is the browser's permission state for the
 * device, when it could be read; `inShell` says the page runs in the desktop shell (which grants
 * the pinned origin without a question, K6: a refusal there is Windows' or the administrator's).
 */
export function deviceProblem(
  error: unknown,
  permission: PermissionState | undefined,
  inShell: boolean,
): DeviceProblem {
  const name = error instanceof Error || error instanceof DOMException ? error.name : '';
  const message = error instanceof Error || error instanceof DOMException ? error.message : '';
  switch (name) {
    case 'NotFoundError':
    case 'DevicesNotFoundError':
    case 'OverconstrainedError':
      return 'none';
    case 'NotReadableError':
    case 'TrackStartError':
    case 'AbortError':
      return 'in-use';
    case 'NotAllowedError':
    case 'PermissionDeniedError':
      // Chromium says "Permission denied by system" when the operating system refused it.
      if (inShell || /system/i.test(message)) return 'system';
      return permission === 'granted' ? 'system' : 'denied';
    default:
      return 'failed';
  }
}

/** What a call opens: a device, or the screen the person shares. */
export type OpenedKind = 'microphone' | 'camera' | 'screen';

/**
 * A failed opening as the application's error report takes it: "NotReadableError: camera could not
 * be opened". Made anew from the error's name and nothing else of it (the message may hold a
 * device's label); a name that is not one plain word is not passed on. Without a stack, which would
 * only name this function.
 */
export function openFailure(kind: OpenedKind, error: unknown): Error {
  const name = error instanceof Error || error instanceof DOMException ? error.name : '';
  return named(
    /^[A-Za-z]{1,40}$/.test(name) ? name : 'UnknownError',
    `${kind} could not be opened`,
  );
}

/** An open device that ended by itself, as the same report takes it; the name is ours. */
export function endedFailure(kind: 'microphone' | 'camera'): Error {
  return named('TrackEnded', `${kind} ended after opening`);
}

function named(name: string, message: string): Error {
  const failure = new Error(message);
  failure.name = name;
  delete failure.stack;
  return failure;
}

/**
 * Whether a track that ended while its device's id is still listed was taken from the call, and not
 * - unplugged: Chromium ends a "default" (or "communications") microphone when the device behind it
 *   goes, and that id then stands for the next one, in another group;
 * - withdrawn: the person took the browser's permission back during the call.
 */
export async function wasTaken(
  kind: 'microphone' | 'camera',
  track: MediaStreamTrack,
): Promise<boolean> {
  if ((await permissionOf(kind)) === 'denied') return false;
  const { deviceId, groupId } = track.getSettings();
  const found = await navigator.mediaDevices.enumerateDevices().catch(() => []);
  const now = found.find((d) => KINDS[d.kind] === kind && d.deviceId === deviceId)?.groupId;
  // A browser that names no group: the listed id decides.
  return !now || !groupId || now === groupId;
}

/** The browser's permission for a device, when the browser says (`undefined` otherwise). */
export async function permissionOf(
  kind: 'microphone' | 'camera',
): Promise<PermissionState | undefined> {
  try {
    const status = await navigator.permissions.query({ name: kind });
    return status.state;
  } catch {
    return undefined;
  }
}
