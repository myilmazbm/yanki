/**
 * Choosing a microphone, speaker or camera. Presentation only: the caller lists the devices
 * (`enumerateDevices`), opens them and renders any preview; these draw the choice.
 *
 * - `DeviceSelect`: the labelled field of the pre-join check and of settings. A native `<select>`,
 *   not a listbox of our own: it already has the label association, the keys (arrows, type-ahead,
 *   Alt+Down), the "combo box, collapsed, <device>" reading, high contrast and touch pickers, and
 *   a chosen device is shown in it without help. A custom listbox would rebuild all that.
 * - `DeviceMenuGroup`: the same choice inside a `Menu` (the call bar's "devices" menu). The kit's
 *   menu radio items carry it: a menu is where an in-call switch belongs (it closes on choice and
 *   returns focus to its button), and it needs only a labelled group around them. A select is not
 *   the in-call switch: it needs a label on screen and two steps (open, choose) inside a bar.
 * - `LevelMeter`: a bar for the microphone's level, drawn from a value the caller measures.
 */
import { CircleAlert } from 'lucide-react';
import { useId, useLayoutEffect, useRef } from 'react';
import type { ReactNode } from 'react';
import { announce, cx, MenuItem, MenuRadioGroup, MenuRadioItem, useT } from '../index.ts';
import './call.css';
import { callMessages } from './messages.ts';

export type DeviceKind = 'microphone' | 'speaker' | 'camera';

export interface DeviceOption {
  /** The device's id (`MediaDeviceInfo.deviceId`). */
  readonly id: string;
  /** Its label; empty before permission is given (a numbered name is shown then). */
  readonly label: string;
}

const kindLabels = {
  microphone: 'deviceMicrophone',
  speaker: 'deviceSpeaker',
  camera: 'deviceCamera',
} as const;
const unnamed = {
  microphone: 'deviceUnnamedMicrophone',
  speaker: 'deviceUnnamedSpeaker',
  camera: 'deviceUnnamedCamera',
} as const;
const none = {
  microphone: 'deviceNoneMicrophone',
  speaker: 'deviceNoneSpeaker',
  camera: 'deviceNoneCamera',
} as const;
const blockedTexts = {
  microphone: 'deviceBlockedMicrophone',
  speaker: 'deviceBlockedSpeaker',
  camera: 'deviceBlockedCamera',
} as const;

function useDeviceName(kind: DeviceKind): (device: DeviceOption, index: number) => string {
  const t = useT(callMessages);
  return (device, index) =>
    device.label === '' ? t(unnamed[kind], { number: index + 1 }) : device.label;
}

export interface DeviceSelectProps {
  readonly kind: DeviceKind;
  readonly devices: readonly DeviceOption[];
  /** The chosen device's id; when it is not in `devices`, the field asks for a choice. */
  readonly value: string | undefined;
  readonly onValueChange: (id: string) => void;
  /** Permission was refused: the field gives way to the refusal and `hint`. */
  readonly blocked?: boolean;
  /**
   * What the screen says under a refusal (where to allow it, Windows privacy settings) and any
   * button ("Try again").
   */
  readonly hint?: ReactNode;
  /**
   * What an empty list means when it is not "none found" (the browser has not been allowed to
   * show the devices yet): said in place of it.
   */
  readonly empty?: string | undefined;
  /** Under the field: the caller's level meter or camera preview. */
  readonly preview?: ReactNode;
  readonly disabled?: boolean;
  readonly className?: string;
}

/**
 * Labelled choice of one kind of device, with its empty state ("No microphone found.") and its
 * refused state. A state message that appears or changes after the first render (permission
 * refused after asking, the last microphone unplugged) is announced politely through the page's
 * live region: a region inserted together with its text is often not read. If the focus was on
 * the field it replaces, the focus moves to the message instead (which a screen reader then
 * reads, so it is not announced as well). The message shown at the first render is page content,
 * read like the rest; the caller announces nothing of this itself.
 */
export function DeviceSelect({
  kind,
  devices,
  value,
  onValueChange,
  blocked = false,
  hint,
  empty,
  preview,
  disabled = false,
  className,
}: DeviceSelectProps) {
  const t = useT(callMessages);
  const name = useDeviceName(kind);
  const id = useId();
  const labelId = `${id}-label`;
  const chosen = devices.some((device) => device.id === value);
  const hasField = !blocked && devices.length > 0;
  const message = hasField ? undefined : blocked ? t(blockedTexts[kind]) : (empty ?? t(none[kind]));
  const messageRef = useRef<HTMLDivElement>(null);
  // Set while the select has the focus. React ignores the blur its removal causes, so the flag is
  // still set when the effect below runs.
  const fieldFocused = useRef(false);
  // The state, not its text: a change of language is not news.
  const state = hasField ? 'field' : blocked ? 'blocked' : empty === undefined ? 'none' : 'empty';
  const shown = useRef(state);
  useLayoutEffect(() => {
    if (shown.current === state) return;
    shown.current = state;
    if (message === undefined) return;
    if (fieldFocused.current) {
      fieldFocused.current = false;
      messageRef.current?.focus();
    } else {
      announce(message, 'polite');
    }
  }, [state, message]);
  let field: ReactNode;
  if (!hasField) {
    field = (
      <div
        ref={messageRef}
        tabIndex={-1}
        className="yc:flex yc:flex-col yc:gap-1 yc:text-sm yc:text-fg"
      >
        <p className="yc:flex yc:items-start yc:gap-2">
          {blocked ? (
            <CircleAlert
              aria-hidden
              className="yc:mt-0.5 yc:size-(--yk-size-icon-sm) yc:shrink-0 yc:text-danger-fg"
            />
          ) : null}
          <span>{message}</span>
        </p>
        {blocked && hint !== undefined ? <div className="yc:text-fg-muted">{hint}</div> : null}
      </div>
    );
  } else {
    field = (
      <select
        id={id}
        value={chosen ? value : ''}
        disabled={disabled}
        onFocus={() => {
          fieldFocused.current = true;
        }}
        onBlur={() => {
          fieldFocused.current = false;
        }}
        onChange={(event) => {
          if (event.currentTarget.value !== '') onValueChange(event.currentTarget.value);
        }}
        className="yc:h-(--yk-size-control-md) yc:w-full yc:min-w-0 yc:rounded-md yc:border yc:border-line-strong yc:bg-surface yc:px-2 yc:text-md yc:text-fg yc:disabled:cursor-not-allowed yc:disabled:opacity-60"
      >
        {chosen ? null : (
          <option value="" disabled>
            {t('deviceChoose')}
          </option>
        )}
        {devices.map((device, index) => (
          <option key={device.id} value={device.id}>
            {name(device, index)}
          </option>
        ))}
      </select>
    );
  }
  return (
    <div
      role="group"
      aria-labelledby={labelId}
      className={cx('yc:flex yc:flex-col yc:gap-1', className)}
    >
      {hasField ? (
        <label id={labelId} htmlFor={id} className="yc:text-sm yc:font-semibold yc:text-fg">
          {t(kindLabels[kind])}
        </label>
      ) : (
        <span id={labelId} className="yc:text-sm yc:font-semibold yc:text-fg">
          {t(kindLabels[kind])}
        </span>
      )}
      {field}
      {preview}
    </div>
  );
}

export interface DeviceMenuGroupProps {
  readonly kind: DeviceKind;
  readonly devices: readonly DeviceOption[];
  readonly value: string | undefined;
  readonly onValueChange: (id: string) => void;
  /** As `DeviceSelect`'s: the permission was refused; what an empty list means otherwise. */
  readonly blocked?: boolean;
  readonly empty?: string | undefined;
}

/**
 * One kind of device as a labelled group of radio items inside a `Menu`; with no device, one
 * disabled item says why. Put two or three in one menu, `MenuSeparator` between them.
 */
export function DeviceMenuGroup({
  kind,
  devices,
  value,
  onValueChange,
  blocked = false,
  empty,
}: DeviceMenuGroupProps) {
  const t = useT(callMessages);
  const name = useDeviceName(kind);
  const labelId = useId();
  return (
    // A plain labelled group, not Radix's: the kit's Menu does not export one. (Importing Radix here
    // by another path split it out of the first load until m5-web-diet; it no longer does, the
    // web README "İlk yük".)
    <div role="group" aria-labelledby={labelId}>
      <div id={labelId} className="yc:px-2 yc:py-1 yc:text-xs yc:font-semibold yc:text-fg-muted">
        {t(kindLabels[kind])}
      </div>
      {devices.length === 0 ? (
        <MenuItem disabled onSelect={() => undefined}>
          <span className="yc:max-w-72">
            {blocked ? t(blockedTexts[kind]) : (empty ?? t(none[kind]))}
          </span>
        </MenuItem>
      ) : (
        <MenuRadioGroup value={value ?? ''} onValueChange={onValueChange}>
          {devices.map((device, index) => (
            <MenuRadioItem key={device.id} value={device.id}>
              {name(device, index)}
            </MenuRadioItem>
          ))}
        </MenuRadioGroup>
      )}
    </div>
  );
}

export interface LevelMeterProps {
  /** 0 (silence) to 1 (full scale); values outside are clamped. */
  readonly level: number;
  readonly className?: string;
}

/**
 * The microphone's level as a bar. Visual only (hidden from screen readers: a value changing
 * several times a second is not something to read). The caller measures and passes the level;
 * a dozen updates a second is plenty.
 */
export function LevelMeter({ level, className }: LevelMeterProps) {
  const clamped = Number.isFinite(level) ? Math.min(Math.max(level, 0), 1) : 0;
  return (
    <span
      aria-hidden
      className={cx(
        'yc:block yc:h-1.5 yc:w-full yc:overflow-hidden yc:rounded-full yc:border yc:border-line yc:bg-sunken',
        className,
      )}
    >
      <span
        className="yc:block yc:h-full yc:origin-left yc:bg-success yc:forced-colors:bg-[Highlight] yc:forced-colors:forced-color-adjust-none"
        style={{ transform: `scaleX(${String(clamped)})` }}
      />
    </span>
  );
}
