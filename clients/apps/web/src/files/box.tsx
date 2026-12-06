// The space a message's files take, known from the message alone (docs/m4-plan.md T12: "the row's
// height is known before any byte of the picture arrives"). The first load draws these boxes while
// the tiles' code loads; the tiles draw into the same boxes, so nothing moves when either arrives.
import type { StoredAttachment } from '@yanki/core';
import { Suspense } from 'react';
import { PartBoundary } from '../shell/PartBoundary.tsx';
import { lazyPart } from '../shell/lazyPart.ts';
import type { AttachmentListProps, Layout, PictureBox } from './view/AttachmentList.tsx';

/** A picture's box at most this wide and high (CSS px); it narrows with the column. */
export const PICTURE_MAX = 320;

/**
 * A picture's box (width, and the aspect ratio that gives its height) from the dimensions the
 * sender declared; `undefined` for a file without them (a tile). A very thin or flat picture still
 * gets 48 px on its short side.
 */
export const pictureBox: PictureBox = ({ width, height }) => {
  if (width === undefined || height === undefined) return undefined;
  const scale = Math.min(1, PICTURE_MAX / width, PICTURE_MAX / height);
  const w = Math.max(48, Math.round(width * scale));
  return { width: w, ratio: w / Math.max(48, Math.round(height * scale)) };
};

/**
 * The classes of the space files take: given to the tiles as a prop, so the lazy chunk imports
 * nothing of the first load (`hand.ts`, `FilesBridge`). `line` is the line under a picture.
 */
const LAYOUT: Layout = {
  list: 'mt-1 flex flex-col items-start gap-1',
  tile: 'flex h-14 w-80 max-w-full items-center gap-2',
  line: 'flex h-6 max-w-full items-center gap-1',
};

/** The tiles: loaded when a file message is first drawn, or on idle. */
export const attachmentListPart = lazyPart('AttachmentList', () =>
  import('./view/AttachmentList.tsx').then((module) => module.AttachmentList),
);
const AttachmentList = attachmentListPart.Component;

/** A message's files: the tiles, or empty boxes of their size while the code loads (or cannot). */
export function Attachments(props: Omit<AttachmentListProps, 'layout' | 'box'>) {
  // The same heights as the tiles: a picture's box with its line under it (h-6 = mb-6), a tile.
  const boxes = (
    <div className={LAYOUT.list}>
      {props.attachments.map((attachment: StoredAttachment) => {
        const box = pictureBox(attachment);
        return box === undefined ? (
          <div key={attachment.id} className={LAYOUT.tile} />
        ) : (
          <div
            key={attachment.id}
            className="mb-6 max-w-full"
            style={{ width: box.width, aspectRatio: box.ratio }}
          />
        );
      })}
    </div>
  );
  return (
    <PartBoundary className="mt-1" keep={boxes}>
      <Suspense fallback={boxes}>
        <AttachmentList {...props} layout={LAYOUT} box={pictureBox} />
      </Suspense>
    </PartBoundary>
  );
}
