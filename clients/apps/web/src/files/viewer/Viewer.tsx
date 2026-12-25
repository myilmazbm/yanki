import type { StoredAttachment } from '@yanki/core';
import { ChevronLeft, ChevronRight, Download, Maximize2, X, ZoomIn, ZoomOut } from 'lucide-react';
import { Dialog as RadixDialog } from 'radix-ui';
import { useEffect, useState } from 'react';
import type { KeyboardEvent } from 'react';
import { useChatClient, useMessageLimits } from '../../data/index.ts';
import { IconButton, Spinner, useT } from '../../ui/index.ts';
import { shownName } from '../size.ts';
import { viewMessages } from '../view/messages.ts';
import { canView, downloadUrl } from '../view/rule.ts';

/** Pictures of the conversation read around the opened one (held on this device; no request). */
const AROUND = 100;
const ZOOMS = [1, 1.5, 2, 3, 4] as const;

interface Item {
  readonly attachment: StoredAttachment;
}

/**
 * The picture viewer (docs/m4-plan.md §1.1): the whole file of a picture the viewer may open
 * (clean, or not scanned while the policy allows it; a type browsers draw), fitted to the screen or
 * zoomed; the previous and next pictures of the conversation as this device holds them (read from
 * the local store when the viewer opens: it costs no request; a picture whose message is not held
 * here is not among them). Keyboard: left and right arrow, + and − (zoom), 0 (fit), Escape (close);
 * the focus returns to the picture that opened it, or, when the list stopped drawing that row
 * meanwhile, to the row through the list (its active message, brought back on screen).
 */
export function PictureViewer({
  conversationId,
  attachmentId,
  attachments,
  seq,
  onClose,
}: {
  readonly conversationId: string;
  readonly attachmentId: string;
  /** The files of the message it was opened from (the list when nothing else is held). */
  readonly attachments: readonly StoredAttachment[];
  readonly seq?: bigint | undefined;
  readonly onClose: () => void;
}) {
  const t = useT(viewMessages);
  const client = useChatClient();
  const { unscannedDownloadAllowed: allowed } = useMessageLimits();
  const own: Item[] = attachments
    .filter((a) => canView(a, allowed))
    .map((attachment) => ({ attachment }));
  const [items, setItems] = useState<readonly Item[]>(own);
  const [current, setCurrent] = useState(attachmentId);
  const [zoom, setZoom] = useState(0);
  /** The picture's address once it has loaded, `failed` when it could not be drawn. */
  const [loaded, setLoaded] = useState<string | null>(null);
  // What had the focus when the viewer opened (the picture): it gets it back.
  const [opener] = useState(() => document.activeElement);
  const [feed] = useState(() => opener?.closest('[role="feed"]'));

  // The conversation's pictures around this message, from the local store.
  useEffect(() => {
    if (seq === undefined) return;
    let live = true;
    // Two reads: the store takes one bound at a time. A read that fails leaves the opened message's
    // own pictures and is not caught here: the page reports it as an unhandled rejection
    // (`data/reporter.ts`).
    void Promise.all([
      client.messageViews(conversationId, { beforeSeq: seq + 1n, limit: AROUND + 1 }),
      client.messageViews(conversationId, { afterSeq: seq, limit: AROUND }),
    ]).then(([before, after]) => {
      if (!live) return;
      const found = [...before, ...after]
        .filter((view) => view.stored?.deletedAt === undefined)
        .flatMap((view) => view.attachments ?? [])
        .filter((a) => canView(a, allowed))
        .map((attachment) => ({ attachment }));
      if (found.some((item) => item.attachment.id === attachmentId)) setItems(found);
    });
    return () => {
      live = false;
    };
  }, [client, conversationId, seq, attachmentId, allowed]);

  const index = Math.max(
    0,
    items.findIndex((item) => item.attachment.id === current),
  );
  const item = items[index];
  const go = (step: number): void => {
    const next = items[index + step];
    if (next === undefined) return;
    setCurrent(next.attachment.id);
    setZoom(0);
    setLoaded(null);
  };
  const onKeyDown = (event: KeyboardEvent): void => {
    const zoomIn = (): void => {
      setZoom((z) => Math.min(ZOOMS.length, z + 1));
    };
    const keys: Partial<Record<string, () => void>> = {
      ArrowLeft: () => {
        go(-1);
      },
      ArrowRight: () => {
        go(1);
      },
      '+': zoomIn,
      '=': zoomIn,
      '-': () => {
        setZoom((z) => Math.max(0, z - 1));
      },
      '0': () => {
        setZoom(0);
      },
    };
    const action = keys[event.key];
    if (action === undefined) return;
    event.preventDefault();
    action();
  };
  if (item === undefined) return null;
  const name = shownName(item.attachment.name);
  const src = downloadUrl(conversationId, item.attachment.id);
  const scale = zoom === 0 ? undefined : ZOOMS[zoom - 1];
  return (
    <RadixDialog.Root
      open
      onOpenChange={(open) => {
        if (!open) onClose();
      }}
    >
      <RadixDialog.Portal>
        <RadixDialog.Overlay className="fixed inset-0 z-(--yk-z-dialog) bg-overlay" />
        <RadixDialog.Content
          onKeyDown={onKeyDown}
          onCloseAutoFocus={(event) => {
            const back =
              opener?.isConnected === true
                ? opener
                : (feed?.querySelector('[data-active]') ?? feed);
            if (back instanceof HTMLElement) {
              event.preventDefault();
              back.focus();
            }
          }}
          className="fixed inset-4 z-(--yk-z-dialog) flex flex-col gap-2 rounded-lg border border-line bg-raised p-3 text-fg shadow-dialog"
        >
          <div className="flex items-center gap-2">
            <RadixDialog.Title className="min-w-0 flex-1 truncate text-md font-semibold">
              {name}
            </RadixDialog.Title>
            <span className="text-xs text-fg-muted">
              {t('viewerPosition', { index: index + 1, count: items.length })}
            </span>
            <IconButton
              label={t('viewerPrevious')}
              icon={<ChevronLeft aria-hidden />}
              size="sm"
              disabled={index === 0}
              onClick={() => {
                go(-1);
              }}
            />
            <IconButton
              label={t('viewerNext')}
              icon={<ChevronRight aria-hidden />}
              size="sm"
              disabled={index === items.length - 1}
              onClick={() => {
                go(1);
              }}
            />
            <IconButton
              label={t('viewerZoomOut')}
              icon={<ZoomOut aria-hidden />}
              size="sm"
              disabled={zoom === 0}
              onClick={() => {
                setZoom((z) => Math.max(0, z - 1));
              }}
            />
            <IconButton
              label={t('viewerZoomIn')}
              icon={<ZoomIn aria-hidden />}
              size="sm"
              disabled={zoom === ZOOMS.length}
              onClick={() => {
                setZoom((z) => Math.min(ZOOMS.length, z + 1));
              }}
            />
            <IconButton
              label={t('viewerFit')}
              icon={<Maximize2 aria-hidden />}
              size="sm"
              disabled={zoom === 0}
              onClick={() => {
                setZoom(0);
              }}
            />
            <a
              href={src}
              download
              aria-label={t('downloadFile', { name })}
              title={t('download')}
              className="inline-flex size-(--yk-size-control-sm) items-center justify-center rounded-md outline-none hover:bg-hover focus-visible:outline-solid [&_svg]:size-(--yk-size-icon-sm)"
            >
              <Download aria-hidden />
            </a>
            <RadixDialog.Close asChild>
              <IconButton label={t('viewerClose')} icon={<X aria-hidden />} size="sm" />
            </RadixDialog.Close>
          </div>
          <RadixDialog.Description className="sr-only">{t('viewerHelp')}</RadixDialog.Description>
          <div
            className={`relative min-h-0 flex-1 rounded-md bg-sunken ${scale === undefined ? 'flex items-center justify-center overflow-hidden' : 'overflow-auto'}`}
          >
            {loaded === src ? null : loaded === 'failed' ? (
              <p className="p-4 text-sm text-fg-muted">{t('viewerFailed')}</p>
            ) : (
              <div className="absolute inset-0 flex items-center justify-center">
                <Spinner label={t('viewerLoading')} />
              </div>
            )}
            {loaded === 'failed' ? null : (
              <img
                key={src}
                src={src}
                alt={name}
                onLoad={() => {
                  setLoaded(src);
                }}
                onError={() => {
                  setLoaded('failed');
                }}
                className={
                  scale === undefined ? 'max-h-full max-w-full object-contain' : 'max-w-none'
                }
                style={
                  scale === undefined || item.attachment.width === undefined
                    ? undefined
                    : { width: item.attachment.width * scale }
                }
              />
            )}
          </div>
        </RadixDialog.Content>
      </RadixDialog.Portal>
    </RadixDialog.Root>
  );
}
