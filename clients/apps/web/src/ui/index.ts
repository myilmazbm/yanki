/**
 * The UI kit of the web app: base components, accessibility helpers and React access to the
 * language and theme. Features import from here only (`../../ui/index.ts`).
 *
 * Setup (in `main.tsx`): `initUi()` before the first render, `<UiProvider>` around the app, and
 * `../styles/index.css` imported once.
 *
 * Rules for screens built on it:
 * - colours, sizes, radii, type and z-order come from the tokens through Tailwind utilities
 *   (`bg-surface`, `text-fg-muted`, `rounded-md`, `text-sm`, `z-(--yk-z-popover)`); Tailwind's
 *   default palette and type scale are switched off, so default names such as `bg-blue-500`
 *   or `text-base` do not exist. Arbitrary values (`bg-[#123456]`, `p-[7px]`) still
 *   compile: `test/ui/no-literals.test.ts` fails on a colour or number in one, outside its
 *   short reviewed list;
 * - every text goes through a catalog (`features/<x>/i18n.{tr,en}.ts`, `useT`);
 * - icons come from `lucide-react`, imported one by one by name, with `aria-hidden` when a text
 *   or label already names the control;
 * - names sort and compare with `@yanki/i18n` (`sortByText`, `foldForMatch`), never with a bare
 *   `sort()` or `toUpperCase()` (enforced by the `localeBlindText` lint rules of `@yanki/config`).
 *
 * A gallery of every component in both themes runs in development at `/src/ui/gallery/`.
 *
 * Two components only lazily loaded screens use (settings, the admin panel, team dialogs) are
 * imported from their own modules, not from here, so they stay out of the first load (anything
 * this file exports is in the first load, used there or not): `./RadioGroup.tsx` (`RadioGroup`)
 * and `./Switch.tsx` (`Switch`).
 *
 * The call kit (`./call/`, M5) is for lazy parts only and is never exported from here. Each piece
 * is imported from its own module, so a part takes only what it draws: `./call/IncomingCall.tsx`
 * (`IncomingCallStack`, `IncomingCallBox`, `isIncomingCallShortcut`), `./call/CallControls.tsx`
 * (`CallToggle`, `CallAction`), `./call/DeviceSelect.tsx` (`DeviceSelect`, `DeviceMenuGroup`,
 * `LevelMeter`), `./call/VideoTile.tsx` (`VideoTile`), `./call/TileGrid.tsx` (`TileGrid`) and
 * `./call/CallStrip.tsx` (`CallStrip`). Its texts are its own catalog (`./call/i18n.{tr,en}.ts`)
 * and its styles its own lazy stylesheet (`./call/call.css`, imported by each piece), whose
 * classes carry the `yc:` prefix (`yc:bg-surface`; the reason is in the file). The call kit takes
 * the kit's first-load pieces (Button, Menu, Avatar...) from this file. (A lazy part that reached a
 * first-load module by another path used to split it out of the first load's chunks, 3.4 kB once;
 * since m5-web-diet every first-load module stays in the first load's chunks by the build's rule
 * (`vite.config.ts`), and such an import costs nothing.)
 */
export { announce, mountAnnouncer } from './announcer.ts';
export type { Politeness } from './announcer.ts';
export { Avatar } from './Avatar.tsx';
export type { AvatarProps, AvatarSize, Presence } from './Avatar.tsx';
export { Badge } from './Badge.tsx';
export type { BadgeProps } from './Badge.tsx';
export { Banner } from './Banner.tsx';
export type { BannerProps, BannerTone } from './Banner.tsx';
export { Button, IconButton } from './Button.tsx';
export type { ButtonProps, ButtonSize, ButtonVariant, IconButtonProps } from './Button.tsx';
export { cx } from './cx.ts';
export { Dialog, DialogClose } from './Dialog.tsx';
export type { DialogProps } from './Dialog.tsx';
export { useListNavigation } from './list-navigation.ts';
export type {
  ListItemProps,
  ListNavigation,
  ListNavigationOptions,
  ListProps,
} from './list-navigation.ts';
export { Logo } from './Logo.tsx';
export type { LogoProps } from './Logo.tsx';
export {
  Menu,
  MenuCheckboxItem,
  MenuItem,
  MenuRadioGroup,
  MenuRadioItem,
  MenuSeparator,
} from './Menu.tsx';
export type { MenuItemProps, MenuProps } from './Menu.tsx';
export {
  setLocalePreference,
  setThemePreference,
  useFormatters,
  useLocale,
  useLocalePreference,
  useResolvedTheme,
  useT,
  useThemePreference,
} from './preferences.ts';
export { Spinner } from './Spinner.tsx';
export type { SpinnerProps } from './Spinner.tsx';
export { TextField } from './TextField.tsx';
export type { TextFieldProps } from './TextField.tsx';
export { Tooltip } from './Tooltip.tsx';
export type { TooltipProps } from './Tooltip.tsx';
export { initUi, UiProvider } from './UiProvider.tsx';
