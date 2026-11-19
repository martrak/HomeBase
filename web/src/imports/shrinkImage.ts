/**
 * Shrinks an image before it's uploaded and shown to Claude (IMAGE_SHRINKING_DECISION.md): one resize to a
 * 2576 px long edge, PNG kept for PNG input (screenshots, where JPEG blurs text), JPEG at 0.85 for photos.
 * The same output is stored and sent to Claude, so the source a reviewer sees is exactly what Claude read.
 * Returns the file untouched if it's already small enough and a type Claude reads; null if it can't be
 * decoded (HEIC outside Safari), in which case the caller uploads the original and says Claude can't read it.
 */
export const MAX_EDGE = 2576;
const CLAUDE_TYPES = ['image/png', 'image/jpeg', 'image/gif', 'image/webp'];

export async function shrinkImage(file: File, maxEdge = MAX_EDGE): Promise<Blob | null> {
  let bitmap: ImageBitmap;
  try {
    bitmap = await createImageBitmap(file, { imageOrientation: 'from-image' }); // turns photos the right way up
  } catch {
    return null;
  }
  try {
    const scale = Math.min(1, maxEdge / Math.max(bitmap.width, bitmap.height));
    if (scale === 1 && CLAUDE_TYPES.includes(file.type)) return file;
    const width = Math.max(1, Math.round(bitmap.width * scale));
    const height = Math.max(1, Math.round(bitmap.height * scale));
    const type = file.type === 'image/png' ? 'image/png' : 'image/jpeg';
    const quality = type === 'image/jpeg' ? 0.85 : undefined;

    if (typeof OffscreenCanvas !== 'undefined') {
      const canvas = new OffscreenCanvas(width, height);
      const ctx = canvas.getContext('2d');
      if (ctx && 'convertToBlob' in canvas) {
        ctx.drawImage(bitmap, 0, 0, width, height);
        return await canvas.convertToBlob({ type, quality });
      }
    }
    // Safari before 16.4: a regular canvas on the main thread.
    const canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    canvas.getContext('2d')!.drawImage(bitmap, 0, 0, width, height);
    return await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, type, quality));
  } finally {
    bitmap.close();
  }
}
