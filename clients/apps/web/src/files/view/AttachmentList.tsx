import type { StoredAttachment } from '@yanki/core';
import { AlertTriangle, Download, File as FileIcon, FileImage, ShieldAlert } from 'lucide-react';
import { Suspense, useEffect, useRef, useState } from 'react';
import type { ReactNode, RefObject } from 'react';
import { useMessageLimits } from '../../data/index.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { lazyPart } from '../../shell/lazyPart.ts';
import { announce, Button, cx, useFormatters, useT } from '../../ui/index.ts';
import { decodeBlurhash } from '../blurhash.ts';
import { formatSize, shownName } from '../size.ts';
import { viewMessages } from './messages.ts';
import {
  asksPreview,
  canDownload,
  canView,
  downloadUrl,
  previewKey,
  previewRefused,
  previewUrl,
  refusePreview,
  shownState,
} from './rule.ts';
import type { ShownState } from './rule.ts';

/** The picture viewer: loaded when a picture is first opened. */
export const viewerPart = lazyPart('PictureViewer', () =>
  import('../viewer/Viewer.tsx').then((module) => module.PictureViewer),
);
const PictureViewer = viewerPart.Component;

/** The classes of the space files take (`box.tsx`: the first load draws the same boxes). */
export interface Layout {
  readonly list: string;
  readonly tile: string;
  readonly line: string;
}

/** A picture's box from its declared dimensions (`box.tsx`'s `pictureBox`). */
export type PictureBox = (
  attachment: Pick<StoredAttachment, 'width' | 'height'>,
) => { readonly width: number; readonly ratio: number } | undefined;

export interface AttachmentListProps {
  readonly layout: Layout;
  readonly box: PictureBox;
  readonly conversationId: string;
  readonly attachments: readonly StoredAttachment[];
  /** The row's tab stop for its controls (the timeline's one-tab-stop movement). */
  readonly tabIndex: number;
  /**
   * The message is not stored yet (an own send before its `Ack`): its files are not reachable on
   * the server until it is, so nothing is asked for.
   */
  readonly pending?: boolean;
  /** The message's `seq`: the viewer's place among the conversation's pictures. */
  readonly seq?: bigint | undefined;
  /**
   * Draws the open viewer (`null` closes it) above the message rows, so it does not go with its
   * row; absent while the message is pending (nothing of it can be opened).
   */
  readonly show?: (conversationId: string, viewer: ReactNode) => void;
}

const STATE_KEYS = {
  scanning: 'scanning',
  clean: 'clean',
  harmful: 'harmful',
  failed: 'failed',
  'not-scanned-blocked': 'notScannedBlocked',
  'not-scanned-allowed': 'notScannedAllowed',
} as const satisfies Record<ShownState, string>;

/** A message's files (docs/m4-plan.md T9–T12): pictures in their boxes, other files as tiles. */
export function AttachmentList({
  layout,
  box,
  conversationId,
  attachments,
  tabIndex,
  pending = false,
  seq,
  show,
}: AttachmentListProps) {
  const t = useT(viewMessages);
  const { unscannedDownloadAllowed: allowed } = useMessageLimits();
  const open = (attachmentId: string): void => {
    const close = (): void => {
      show?.(conversationId, null);
    };
    show?.(
      conversationId,
      <PartBoundary className="mt-1" onFailed={close}>
        <Suspense fallback={null}>
          <PictureViewer
            conversationId={conversationId}
            attachmentId={attachmentId}
            attachments={attachments}
            seq={seq}
            onClose={close}
          />
        </Suspense>
      </PartBoundary>,
    );
  };
  return (
    <ul aria-label={t('listLabel')} className={layout.list}>
      {attachments.map((attachment) => (
        <Tile
          key={attachment.id}
          layout={layout}
          box={box(attachment)}
          conversationId={conversationId}
          attachment={attachment}
          allowed={allowed}
          pending={pending}
          tabIndex={tabIndex}
          onOpen={() => {
            open(attachment.id);
          }}
        />
      ))}
    </ul>
  );
}

function Tile({
  layout,
  box,
  conversationId,
  attachment,
  allowed,
  pending,
  tabIndex,
  onOpen,
}: {
  readonly layout: Layout;
  readonly box: ReturnType<PictureBox>;
  readonly conversationId: string;
  readonly attachment: StoredAttachment;
  readonly allowed: boolean;
  readonly pending: boolean;
  readonly tabIndex: number;
  readonly onOpen: () => void;
}) {
  const t = useT(viewMessages);
  const format = useFormatters();
  const name = shownName(attachment.name);
  const size = formatSize(attachment.size, format);
  const state = shownState(attachment, allowed);
  // What the server said when the person tried to download a file the announced policy forbids,
  // and whether it is being asked (a second press meanwhile asks nothing).
  const [tried, setTried] = useState<Tried>();
  const [checking, setChecking] = useState(false);
  const asking = useRef(false);
  const words =
    pending && state === 'scanning'
      ? t('sending')
      : t((state === 'not-scanned-blocked' ? tried : undefined) ?? STATE_KEYS[state]);
  const download = !pending && canDownload(attachment, allowed);
  const bad = state === 'harmful' || state === 'failed';
  const tone = bad ? 'text-danger-fg' : state.startsWith('not-scanned') ? 'text-warning' : '';
  const label = t('fileLabel', { name, size, state: words });
  const url = downloadUrl(conversationId, attachment.id);
  const downloadLink = download ? (
    <a
      href={url}
      download
      tabIndex={tabIndex}
      aria-label={t('downloadFile', { name })}
      title={t('download')}
      className="inline-flex size-(--yk-size-control-sm) shrink-0 items-center justify-center rounded-md text-fg outline-none hover:bg-hover focus-visible:outline-solid [&_svg]:size-(--yk-size-icon-sm)"
    >
      <Download aria-hidden />
    </a>
  ) : !pending && state === 'not-scanned-blocked' ? (
    // The policy was announced when the connection opened and may have changed since: the person
    // may ask. One ranged read of the first byte asks the server; only an allowed answer starts the
    // download. Nothing is asked before the press.
    <Button
      size="sm"
      variant="ghost"
      className="shrink-0"
      tabIndex={tabIndex}
      aria-label={t('tryDownloadFile', { name })}
      aria-busy={checking}
      onClick={() => {
        if (asking.current) return;
        asking.current = true;
        setChecking(true);
        void tryDownload(url).then((answer) => {
          asking.current = false;
          setChecking(false);
          setTried(answer);
          announce(t(answer));
        });
      }}
    >
      {t(checking ? 'tryDownloadChecking' : 'tryDownload')}
    </Button>
  ) : null;

  if (box === undefined) {
    const Icon = bad
      ? ShieldAlert
      : attachment.mediaType.startsWith('image/')
        ? FileImage
        : FileIcon;
    return (
      <li className="max-w-full">
        <div
          role="group"
          aria-label={label}
          className={cx(
            layout.tile,
            'rounded-md border px-2',
            bad ? 'border-danger' : 'border-line',
          )}
        >
          <Icon
            aria-hidden
            className={cx('size-(--yk-size-icon-md) shrink-0', tone || 'text-fg-muted')}
          />
          <div aria-hidden className="min-w-0 flex-1">
            <div className="truncate text-sm">{name}</div>
            <div className="truncate text-xs text-fg-muted">
              {size} · <span className={tone}>{words}</span>
            </div>
          </div>
          {downloadLink}
        </div>
      </li>
    );
  }

  const viewable = !pending && canView(attachment, allowed);
  const picture = (
    <Picture
      conversationId={conversationId}
      attachment={attachment}
      allowed={allowed}
      pending={pending}
      bad={bad}
      words={words}
    />
  );
  return (
    <li className="max-w-full" role="group" aria-label={label}>
      {viewable ? (
        <button
          type="button"
          tabIndex={tabIndex}
          onClick={onOpen}
          aria-label={t('openPicture', { name })}
          className="relative block max-w-full overflow-hidden rounded-md bg-sunken outline-none focus-visible:outline-solid"
          style={{ width: box.width, aspectRatio: box.ratio }}
        >
          {picture}
        </button>
      ) : (
        <div
          className="relative max-w-full overflow-hidden rounded-md bg-sunken"
          style={{ width: box.width, aspectRatio: box.ratio }}
        >
          {picture}
        </div>
      )}
      <div className={cx(layout.line, 'text-xs text-fg-muted')} style={{ width: box.width }}>
        <span aria-hidden className="min-w-0 flex-1 truncate">
          {name} · {size} · <span className={tone}>{words}</span>
        </span>
        {downloadLink}
      </div>
    </li>
  );
}

/** The words for what a "try to download" found. */
type Tried =
  | 'notScannedStarted'
  | 'notScannedRefused'
  | 'tryDownloadFailed'
  | 'tryDownloadSignIn'
  | 'tryDownloadGone';

/**
 * Asks the server whether a file the announced policy forbids may be downloaded now (one ranged read
 * of its first byte) and, when it may, starts the download; returns the words for what happened.
 * `409`: the file's state does not allow it (on this server: not scanned; a share object that no
 * longer matches its row answers the same, T11). `401`: the session ended. `403`/`404`: the file is
 * out of reach (the message deleted, the person no longer a member). The download that follows an
 * allowed answer is a second request the tile does not see: if it fails (the session ended in
 * between, another node's policy not yet changed), the browser's download list says so.
 */
async function tryDownload(url: string): Promise<Tried> {
  try {
    const response = await fetch(url, {
      credentials: 'same-origin',
      headers: { Range: 'bytes=0-0' },
    });
    void response.body?.cancel();
    if (response.status === 409) return 'notScannedRefused';
    if (response.status === 401) return 'tryDownloadSignIn';
    if (response.status === 403 || response.status === 404) return 'tryDownloadGone';
    if (!response.ok) return 'tryDownloadFailed';
  } catch {
    return 'tryDownloadFailed';
  }
  const link = document.createElement('a');
  link.href = url;
  link.download = '';
  link.click();
  return 'notScannedStarted';
}

/** The inside of a picture's box: the placeholder, then the preview once it is there. */
function Picture({
  conversationId,
  attachment,
  allowed,
  pending,
  bad,
  words,
}: {
  readonly conversationId: string;
  readonly attachment: StoredAttachment;
  readonly allowed: boolean;
  readonly pending: boolean;
  readonly bad: boolean;
  readonly words: string;
}) {
  const box = useRef<HTMLSpanElement>(null);
  const key = previewKey(attachment, allowed);
  const asked = !pending && asksPreview(attachment, allowed);
  const src = usePreview(asked ? previewUrl(conversationId, attachment.id) : undefined, key, box);
  if (bad)
    return (
      <span className="absolute inset-0 flex flex-col items-center justify-center gap-1 p-2 text-center text-xs text-danger-fg">
        <AlertTriangle aria-hidden className="size-(--yk-size-icon-md)" />
        <span aria-hidden>{words}</span>
      </span>
    );
  return (
    <span ref={box} className="absolute inset-0">
      {attachment.placeholder === undefined ? null : <Placeholder hash={attachment.placeholder} />}
      {src === undefined ? null : (
        <img src={src} alt="" className="absolute inset-0 size-full object-cover" />
      )}
    </span>
  );
}

const DOTS = 32;

/** The sender's blurhash, drawn on a canvas (the CSP allows no `data:` image). */
function Placeholder({ hash }: { readonly hash: string }) {
  const canvas = useRef<HTMLCanvasElement>(null);
  useEffect(() => {
    const context = canvas.current?.getContext('2d');
    const pixels = decodeBlurhash(hash, DOTS, DOTS);
    if (context === null || context === undefined || pixels === undefined) return;
    context.putImageData(new ImageData(pixels, DOTS, DOTS), 0, 0);
  }, [hash]);
  return (
    <canvas
      ref={canvas}
      width={DOTS}
      height={DOTS}
      aria-hidden
      className="absolute inset-0 size-full"
    />
  );
}

/**
 * The preview's bytes once its box is on screen (not before: a conversation scrolled past asks
 * for nothing), as a `blob:` address (the CSP's image rule). A 404 is final for the view
 * (`refusePreview`); a network failure is asked again when the tile is drawn again.
 */
function usePreview(
  url: string | undefined,
  key: string,
  box: RefObject<HTMLElement | null>,
): string | undefined {
  const [shown, setShown] = useState<{ readonly key: string; readonly src: string }>();
  useEffect(() => {
    if (url === undefined || previewRefused(key)) return undefined;
    let live = true;
    let made: string | undefined;
    const controller = new AbortController();
    const load = (): void => {
      fetch(url, { credentials: 'same-origin', signal: controller.signal }).then(
        async (response) => {
          if (response.status === 404) {
            refusePreview(key);
            return;
          }
          if (!response.ok) return;
          const blob = await response.blob();
          if (!live) return;
          made = URL.createObjectURL(blob);
          setShown({ key, src: made });
        },
        () => undefined,
      );
    };
    let observer: IntersectionObserver | undefined;
    const element = box.current;
    if (typeof IntersectionObserver === 'undefined' || element === null) load();
    else {
      observer = new IntersectionObserver((entries) => {
        if (!entries.some((entry) => entry.isIntersecting)) return;
        observer?.disconnect();
        load();
      });
      observer.observe(element);
    }
    return () => {
      live = false;
      observer?.disconnect();
      controller.abort();
      if (made !== undefined) URL.revokeObjectURL(made);
    };
  }, [url, key, box]);
  return url !== undefined && shown?.key === key ? shown.src : undefined;
}
