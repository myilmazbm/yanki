import type { FileInput, UploadSource } from '@yanki/core/uploads';
import { MAX_THUMBNAIL_BYTES } from '@yanki/core/uploads';
import { encodeBlurhash } from '../blurhash.ts';

/**
 * What the sending browser makes of a picture (docs/m4-plan.md T9, K12): its pixel size with the
 * camera's orientation applied, a thumbnail (JPEG, which every supported browser writes) and the
 * blurhash placeholder. The work runs off the page's thread where the browser allows:
 * `createImageBitmap` decodes and scales in the browser's image decoder, the JPEG is written by
 * `convertToBlob` / `toBlob` (asynchronous); what runs on the page's thread is drawing one small
 * bitmap and the placeholder's sums over at most 32 × 32 pixels. One picture at a time (the caller
 * awaits each), so the memory of only one decoded picture is held. A picture the browser cannot
 * decode (a type it does not read, a damaged file) gives nothing: the file goes without a preview.
 */

/** The thumbnail's longest side (px): the tile's 320 CSS px at a 1.5 device pixel ratio. */
export const THUMBNAIL_SIDE = 480;
/** The placeholder is computed from at most this many pixels a side. */
const PLACEHOLDER_SIDE = 32;
/** A larger file is not decoded for a thumbnail (its decoded pixels could take gigabytes). */
export const DECODE_MAX_BYTES = 50 * 1024 * 1024;
/**
 * A picture of more pixels is not decoded for a thumbnail: a few MB of compressed PNG or a large
 * scan can be 20000 × 20000 px, 1.6 GB decoded. 100 MP is 400 MB held for a moment (a 6000 × 4000
 * photograph is 24 MP). Its dimensions are still sent, so its box is known before it arrives.
 */
export const DECODE_MAX_PIXELS = 100_000_000;
/** The contract's bound on dimensions (T10). */
const MAX_DIMENSION = 65_535;

/** The bytes of a `File` or `Blob`, read a range at a time (`UploadSource`). */
export function blobSource(blob: Blob): UploadSource {
  return {
    size: blob.size,
    read: async (start, end) => new Uint8Array(await blob.slice(start, end).arrayBuffer()),
  };
}

/** A picture type a browser may decode (SVG is never decoded: it is a document, not pixels). */
export function isPicture(type: string): boolean {
  return type.startsWith('image/') && type !== 'image/svg+xml';
}

interface Surface {
  readonly context: OffscreenCanvasRenderingContext2D | CanvasRenderingContext2D;
  readonly encode: (quality: number) => Promise<Blob | null>;
}

function surface(width: number, height: number): Surface | undefined {
  if (typeof OffscreenCanvas !== 'undefined') {
    const canvas = new OffscreenCanvas(width, height);
    const context = canvas.getContext('2d');
    if (context === null) return undefined;
    return {
      context,
      encode: (quality) => canvas.convertToBlob({ type: 'image/jpeg', quality }),
    };
  }
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  const context = canvas.getContext('2d');
  if (context === null) return undefined;
  return {
    context,
    encode: (quality) =>
      new Promise((resolve) => {
        canvas.toBlob(resolve, 'image/jpeg', quality);
      }),
  };
}

const fit = (width: number, height: number, side: number): [number, number] => {
  const scale = Math.min(1, side / Math.max(width, height));
  return [Math.max(1, Math.round(width * scale)), Math.max(1, Math.round(height * scale))];
};

/**
 * The picture's size without decoding its pixels: an image element reads the header and fires
 * `load` (the browser decodes an element's pixels only when it is drawn; this one never is, and
 * `decode()` is not called). The size has the camera's orientation applied (`image-orientation:
 * from-image`, the default). `undefined` when the browser cannot read the picture.
 */
function naturalSize(file: Blob): Promise<{ width: number; height: number } | undefined> {
  return new Promise((resolve) => {
    let url: string;
    try {
      url = URL.createObjectURL(file);
    } catch {
      resolve(undefined);
      return;
    }
    const image = new Image();
    const done = (size: { width: number; height: number } | undefined) => {
      image.onload = null;
      image.onerror = null;
      image.removeAttribute('src');
      URL.revokeObjectURL(url);
      resolve(size);
    };
    image.onload = () => {
      done({ width: image.naturalWidth, height: image.naturalHeight });
    };
    image.onerror = () => {
      done(undefined);
    };
    image.src = url;
  });
}

/** The preview fields of a picture; empty when it cannot be decoded. */
export async function pictureFields(
  file: Blob,
): Promise<Pick<FileInput, 'width' | 'height' | 'placeholder' | 'thumbnail'>> {
  if (!isPicture(file.type) || file.size > DECODE_MAX_BYTES) return {};
  const size = await naturalSize(file);
  if (size === undefined) return {};
  if (
    size.width < 1 ||
    size.height < 1 ||
    size.width > MAX_DIMENSION ||
    size.height > MAX_DIMENSION
  )
    return {};
  // Too many pixels to decode here: the box is known, the picture goes without a thumbnail.
  if (size.width * size.height > DECODE_MAX_PIXELS) return { ...size };
  let full: ImageBitmap | undefined;
  let small: ImageBitmap | undefined;
  let tiny: ImageBitmap | undefined;
  try {
    full = await createImageBitmap(file, { imageOrientation: 'from-image' });
    const { width, height } = full;
    if (width < 1 || height < 1 || width > MAX_DIMENSION || height > MAX_DIMENSION) return {};
    const [tw, th] = fit(width, height, THUMBNAIL_SIDE);
    small = await createImageBitmap(full, {
      resizeWidth: tw,
      resizeHeight: th,
      resizeQuality: 'high',
    });
    full.close();
    full = undefined;
    const target = surface(tw, th);
    if (target === undefined) return { width, height };
    // A picture with transparency is laid on white: JPEG has no alpha.
    target.context.fillStyle = '#fff';
    target.context.fillRect(0, 0, tw, th);
    target.context.drawImage(small, 0, 0);
    let thumbnail: Blob | null = null;
    for (const quality of [0.82, 0.6]) {
      thumbnail = await target.encode(quality);
      if (thumbnail !== null && thumbnail.size <= MAX_THUMBNAIL_BYTES) break;
    }
    const [pw, ph] = fit(tw, th, PLACEHOLDER_SIDE);
    tiny = await createImageBitmap(small, { resizeWidth: pw, resizeHeight: ph });
    const dots = surface(pw, ph);
    let placeholder: string | undefined;
    if (dots !== undefined) {
      dots.context.fillStyle = '#fff';
      dots.context.fillRect(0, 0, pw, ph);
      dots.context.drawImage(tiny, 0, 0);
      placeholder = encodeBlurhash(dots.context.getImageData(0, 0, pw, ph).data, pw, ph);
    }
    return {
      width,
      height,
      ...(placeholder === undefined ? {} : { placeholder }),
      ...(thumbnail === null || thumbnail.size > MAX_THUMBNAIL_BYTES
        ? {}
        : { thumbnail: { source: blobSource(thumbnail), mediaType: 'image/jpeg' } }),
    };
  } catch {
    // Not decodable here: no preview; the file itself still goes.
    return {};
  } finally {
    full?.close();
    small?.close();
    tiny?.close();
  }
}
