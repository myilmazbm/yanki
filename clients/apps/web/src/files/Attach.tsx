import { Paperclip } from 'lucide-react';
import { useRef, useState } from 'react';
import type { ClipboardEvent, DragEvent, ReactNode } from 'react';
import { lazyPart } from '../shell/lazyPart.ts';
import { cx, IconButton } from '../ui/index.ts';
import { filesBridge, handFiles } from './hand.ts';
import type { FileTarget } from './hand.ts';

/**
 * What the first load holds of the file interface (docs/m4-plan.md T12): the button, a drop and a
 * paste, each of which only hands the files over (`hand.ts`); the rest is the lazy part.
 */

/** The writing field's part: the files of its sets, their progress and choices. */
export const filesTrayPart = lazyPart('FilesTray', () =>
  import('./runtime/Tray.tsx').then((module) => {
    module.connectFiles(filesBridge);
    return module.FilesTray;
  }),
);

/** The attach button: the system's file picker, several files at once. */
export function AttachButton({
  target,
  label,
}: {
  readonly target: FileTarget;
  readonly label: string;
}) {
  const input = useRef<HTMLInputElement>(null);
  return (
    <>
      <IconButton
        label={label}
        icon={<Paperclip aria-hidden />}
        size="sm"
        onClick={() => input.current?.click()}
      />
      <input
        ref={input}
        type="file"
        multiple
        hidden
        onChange={(event) => {
          handFiles(target, event.target.files);
          event.target.value = '';
        }}
      />
    </>
  );
}

/**
 * A drop anywhere in it is one message to `target` (outlined while files are dragged over it);
 * `enabled` false lets a drop do nothing (the window's guard keeps the browser from opening the
 * file, `attach.ts`).
 */
export function FileDropZone({
  target,
  enabled,
  className,
  children,
}: {
  readonly target: FileTarget;
  readonly enabled: boolean;
  readonly className: string;
  readonly children: ReactNode;
}) {
  const [over, setOver] = useState(false);
  const files = (event: DragEvent): boolean =>
    enabled && event.dataTransfer.types.includes('Files');
  return (
    <div
      className={cx(className, over && 'ring-2 ring-accent ring-inset')}
      onDragOver={(event) => {
        if (!files(event)) return;
        event.preventDefault();
        setOver(true);
      }}
      onDragLeave={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setOver(false);
      }}
      onDrop={(event) => {
        setOver(false);
        if (!files(event)) return;
        event.preventDefault();
        handFiles(target, event.dataTransfer.files);
      }}
    >
      {children}
    </div>
  );
}

/**
 * The files of a paste into the writing field are handed over (the paste then inserts nothing). A
 * paste that carries text besides pictures (a selection copied from a document or a spreadsheet,
 * whose picture is a rendering of the text) stays a text paste.
 */
export function pasteFiles(event: ClipboardEvent, target: FileTarget): void {
  const data = event.clipboardData;
  if (
    data.files.length === 0 ||
    (data.getData('text/plain').trim() !== '' &&
      [...data.files].every((file) => file.type.startsWith('image/')))
  )
    return;
  event.preventDefault();
  handFiles(target, data.files, true);
}
