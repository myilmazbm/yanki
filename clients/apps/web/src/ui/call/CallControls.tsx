/**
 * The call bar's buttons: on/off toggles for the microphone, the camera and screen sharing, and
 * the plain actions (leave, end for everyone, more). Presentation only: the caller owns the
 * devices, the state and the keyboard shortcut; these draw it.
 *
 * States, each told apart by more than colour:
 * - on/off (toggles): `aria-pressed`; the icon is slashed when off and the button is filled when on;
 * - busy (a device is being opened): a turning spinner replaces the icon, the button reports
 *   "Opening" as its description and ignores presses, and keeps focus (`aria-disabled`, not
 *   `disabled`: a disabled button drops the focus it had);
 * - disabled with a reason (a webinar viewer cannot publish): a dashed outline, `aria-disabled`,
 *   the reason as its description and its tooltip; still focusable, so the reason can be read.
 *
 * Busy or disabled, a button also cancels the pointer press and the keys (Enter, Space, Arrow
 * Down) a menu opens on: `aria-disabled` does not stop Radix's menu trigger, but its handlers skip
 * an event that was already cancelled, so `CallAction kind="more"` stays shut too.
 */
import {
  Ellipsis,
  LoaderCircle,
  Mic,
  MicOff,
  PhoneOff,
  ScreenShare,
  ScreenShareOff,
  Video,
  VideoOff,
} from 'lucide-react';
import { useId } from 'react';
import type {
  ComponentPropsWithRef,
  KeyboardEvent,
  MouseEvent,
  PointerEvent,
  ReactElement,
} from 'react';
import { cx, Tooltip, useT } from '../index.ts';
import './call.css';
import { callMessages } from './messages.ts';

interface ControlButtonProps extends Omit<
  ComponentPropsWithRef<'button'>,
  'children' | 'aria-label'
> {
  readonly label: string;
  readonly icon: ReactElement;
  /** Draw the label next to the icon (leave, end); otherwise it is the name and the tooltip. */
  readonly showLabel?: boolean;
  readonly tone?: 'neutral' | 'danger';
  /** Toggle state; `undefined` for a plain action. */
  readonly pressed?: boolean;
  readonly busy?: boolean;
  readonly disabledReason?: string;
  /** Tooltip text; defaults to the label. */
  readonly tip?: string;
  /** The shortcut as shown, e.g. "Ctrl+Shift+M"; added to the tooltip. */
  readonly shortcut?: string;
}

/**
 * The button under a tooltip. Radix adds the open tooltip to the trigger's `aria-describedby`; it
 * repeats the name, so only the button's own description (busy, disabled reason) is kept.
 */
function TooltipTarget({
  describedBy,
  ...props
}: ComponentPropsWithRef<'button'> & { readonly describedBy: string | undefined }) {
  return <button {...props} type="button" aria-describedby={describedBy} />;
}

/** The keys a menu trigger opens on. */
const opensMenu = new Set(['Enter', ' ', 'ArrowDown']);

function ControlButton({
  label,
  icon,
  showLabel = false,
  tone = 'neutral',
  pressed,
  busy = false,
  disabledReason,
  tip,
  shortcut,
  onClick,
  onPointerDown,
  onKeyDown,
  className,
  ...rest
}: ControlButtonProps) {
  const t = useT(callMessages);
  const descriptionId = useId();
  const inert = busy || disabledReason !== undefined;
  const description = disabledReason ?? (busy ? t('opening') : undefined);
  const tipText = disabledReason ?? tip ?? label;
  const button = (
    <TooltipTarget
      {...rest}
      aria-label={showLabel ? undefined : label}
      aria-pressed={pressed}
      aria-disabled={inert || undefined}
      describedBy={description === undefined ? undefined : descriptionId}
      onClick={(event: MouseEvent<HTMLButtonElement>) => {
        if (inert) {
          event.preventDefault();
          return;
        }
        onClick?.(event);
      }}
      onPointerDown={(event: PointerEvent<HTMLButtonElement>) => {
        if (inert) event.preventDefault();
        onPointerDown?.(event);
      }}
      onKeyDown={(event: KeyboardEvent<HTMLButtonElement>) => {
        if (inert && opensMenu.has(event.key)) event.preventDefault();
        onKeyDown?.(event);
      }}
      className={cx(
        'yc:inline-flex yc:h-(--yk-size-control-lg) yc:shrink-0 yc:items-center yc:justify-center yc:gap-2 yc:rounded-full yc:border-2 yc:font-semibold yc:whitespace-nowrap yc:select-none yc:transition-colors yc:duration-(--yk-duration-fast) yc:[&_svg]:size-(--yk-size-icon-md) yc:[&_svg]:shrink-0',
        showLabel ? 'yc:px-4 yc:text-md' : 'yc:w-(--yk-size-control-lg)',
        tone === 'danger'
          ? 'yc:border-transparent yc:bg-danger yc:text-fg-on-danger yc:enabled:hover:bg-danger-hover'
          : pressed === true
            ? 'yc:border-accent yc:bg-selected yc:text-fg yc:hover:bg-hover'
            : 'yc:border-line-strong yc:bg-surface yc:text-fg yc:hover:bg-hover',
        // High contrast drops the fills: a pressed toggle takes the system's selection colours.
        pressed === true &&
          'yc:forced-colors:border-[Highlight] yc:forced-colors:bg-[Highlight] yc:forced-colors:text-[HighlightText] yc:forced-colors:forced-color-adjust-none',
        disabledReason !== undefined && 'yc:border-dashed yc:opacity-60',
        inert && 'yc:cursor-not-allowed',
        className,
      )}
    >
      {busy ? <LoaderCircle aria-hidden className="yc:animate-spin" /> : icon}
      {showLabel ? <span>{label}</span> : null}
    </TooltipTarget>
  );
  return (
    <>
      {showLabel && shortcut === undefined && disabledReason === undefined ? (
        button
      ) : (
        <Tooltip
          content={
            shortcut === undefined ? tipText : t('withShortcut', { text: tipText, key: shortcut })
          }
        >
          {button}
        </Tooltip>
      )}
      {description === undefined ? null : (
        <span id={descriptionId} hidden>
          {description}
        </span>
      )}
    </>
  );
}

export type CallToggleKind = 'microphone' | 'camera' | 'screen';

export interface CallToggleProps {
  readonly kind: CallToggleKind;
  /** The microphone or camera is sending, the screen is being shared. */
  readonly on: boolean;
  readonly onToggle: () => void;
  /** The device is being opened (or the share picked): presses are ignored meanwhile. */
  readonly busy?: boolean;
  /** Why the toggle cannot be used now; set, it disables the toggle (a webinar viewer). */
  readonly disabledReason?: string;
  /** The shortcut as shown in the tooltip ("Ctrl+Shift+M"); the caller handles the key. */
  readonly shortcut?: string;
  /** The same shortcut in `aria-keyshortcuts` form ("Control+Shift+M"). */
  readonly ariaKeyShortcuts?: string;
  readonly className?: string;
}

const toggles: Record<
  CallToggleKind,
  {
    readonly label: 'microphone' | 'camera' | 'screenShare';
    readonly on: ReactElement;
    readonly off: ReactElement;
  }
> = {
  microphone: { label: 'microphone', on: <Mic aria-hidden />, off: <MicOff aria-hidden /> },
  camera: { label: 'camera', on: <Video aria-hidden />, off: <VideoOff aria-hidden /> },
  screen: {
    label: 'screenShare',
    on: <ScreenShare aria-hidden />,
    off: <ScreenShareOff aria-hidden />,
  },
};

/**
 * On/off button of the call bar. Its name stays the same ("Microphone"); `aria-pressed` says
 * whether it is on, the tooltip says it in words ("Microphone: off (Ctrl+Shift+M)").
 */
export function CallToggle({
  kind,
  on,
  onToggle,
  busy = false,
  disabledReason,
  shortcut,
  ariaKeyShortcuts,
  className,
}: CallToggleProps) {
  const t = useT(callMessages);
  const toggle = toggles[kind];
  const label = t(toggle.label);
  return (
    <ControlButton
      label={label}
      icon={on ? toggle.on : toggle.off}
      pressed={on}
      busy={busy}
      {...(disabledReason === undefined ? {} : { disabledReason })}
      tip={t('toggleState', { label, state: t(on ? 'toggleOn' : 'toggleOff') })}
      {...(shortcut === undefined ? {} : { shortcut })}
      {...(ariaKeyShortcuts === undefined ? {} : { 'aria-keyshortcuts': ariaKeyShortcuts })}
      onClick={onToggle}
      className={className}
    />
  );
}

export type CallActionKind = 'leave' | 'end' | 'more';

export interface CallActionProps extends Omit<
  ComponentPropsWithRef<'button'>,
  'children' | 'aria-label' | 'type'
> {
  /** `leave` (red, labelled), `end` for everyone (red, labelled), `more` (opens a menu). */
  readonly kind: CallActionKind;
  readonly busy?: boolean;
  readonly disabledReason?: string;
  readonly shortcut?: string;
}

/**
 * A plain action of the call bar. `more` is meant as a `Menu` trigger
 * (`<Menu trigger={<CallAction kind="more" />}>`): it passes on the props and ref the menu gives.
 */
export function CallAction({ kind, ...rest }: CallActionProps) {
  const t = useT(callMessages);
  if (kind === 'more')
    return <ControlButton {...rest} label={t('more')} icon={<Ellipsis aria-hidden />} />;
  return (
    <ControlButton
      {...rest}
      label={t(kind === 'leave' ? 'leave' : 'endForEveryone')}
      icon={<PhoneOff aria-hidden />}
      showLabel
      tone="danger"
    />
  );
}
