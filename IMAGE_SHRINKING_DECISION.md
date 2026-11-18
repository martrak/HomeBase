# Decision: shrinking images before upload

Status: decided, not started. Applies to the cloud version (see `CLOUD_PWA_PLAN.md`, phase 2).

## Decision

Don't port Contactify's pre-upload compression (`Contactify/frontend/src/utils/imageProcessing.js`, built on `browser-image-compression`). Instead, write one small Homebase helper:

```ts
shrinkImage(file: File, maxEdge = 2576): Promise<Blob | null>
```

- Decodes with `createImageBitmap`, which also turns photos the right way up.
- Resizes and encodes on an `OffscreenCanvas` with `convertToBlob`, so the page doesn't freeze while it works.
- Keeps PNG for screenshots and other PNG input, because JPEG blurs text. Encodes photos as JPEG at quality 0.85.
- Leaves an image untouched if it's already within `maxEdge` and is a type Claude accepts.
- Returns `null` if the image can't be decoded, for example HEIC outside Safari. The caller then uploads the original and tells the user Claude can't read it.

**The same output goes to both places**: the S3 upload and the image block sent to Claude. There's one image path, one size, and the stored source image is exactly what Claude saw.

## What Contactify does

- `compressImage(file)` uses the options `{ maxSizeMB: 3.75, maxWidthOrHeight: 3000, useWebWorker: true, fileType: file.type }`.
- It runs before uploading in `ImageUpload/useContactManager.js` and `EnvelopeWidget/index.jsx`.
- If compression fails, it uploads the original.

## Shrinking is still required; only the method changes

Images sent to Claude **must** be shrunk. The Claude API allows at most 10 MB per image as base64, which is about 7.5 MB of raw file, and 8000 px on either side. Phone photos can break both:
- A 48 MP iPhone photo is 8064×6048, already over 8000 px, and can be over 7.5 MB as a JPEG.
- A large PNG screenshot or scan can also be over 7.5 MB.

Resizing to a long edge of 2576 px always brings an image well under both limits, typically to 0.5–1.5 MB. So Homebase needs a resize, but not a loop that keeps lowering quality until the file reaches a target size. That loop is what Contactify's library provides.

## Why not port it

1. **Its main feature solves a problem Homebase doesn't have.** The library's advantage is shrinking to a target file size, re-encoding at lower quality until the file is under `maxSizeMB`. Contactify needs that because its server rejects files of 4 MB and over, and 3.75 MB of raw image is about 5 MB as base64, which matches Bedrock's 5 MB limit per image. Homebase uploads straight to S3 (limit 30 MB) and sends images to the Claude API from the browser (limit 10 MB base64 per image). Neither is a hard ceiling for a resized image: a single resize to 2576 px produces roughly 0.5–1.5 MB. Here compression is only about faster uploads on mobile data and less storage.
2. **Its size settings are wrong for Homebase's model.** `maxWidthOrHeight: 3000` is above the 2576 px long edge that Haiku 5.5 (high-resolution tier) uses, so Claude would scale every large image down again. The bytes above 2576 px are wasted on upload and storage.
3. **It would mean two ways of doing the same job.** The assistant already resizes images with canvas code (`imageBlock` in `web/src/assistant/apiChat.ts`). Adding the library would give one resize for uploads and another for Claude, with different sizes and formats, so the stored source image wouldn't match what Claude read.
4. **It keeps the input type.** With `fileType: file.type`, a large PNG photo stays PNG, which compresses poorly. Homebase wants JPEG for photos and PNG for screenshots.
5. **It doesn't fix the hard case.** It can't decode HEIC outside Safari either, so it adds nothing over `createImageBitmap` there.
6. **It's a dependency for about 30 lines of code.** Its last release (2.0.2) was in 2023. Its other advantages are matched by current browsers: `createImageBitmap` turns photos the right way up, `OffscreenCanvas` keeps the work off the main thread, and re-encoding removes GPS location data either way.

## What it gives up

- **No target-size retry loop.** If Homebase ever gets a hard per-file limit below what one resize produces, add a second pass at lower JPEG quality. That's a few lines in the helper.
- **Older browsers.** `OffscreenCanvas.convertToBlob` needs Safari 16.4 or later. On older browsers, fall back to a regular canvas and `toBlob` on the main thread.
- **We own the code.** That's acceptable for a function this small. If owning it turns out to be a burden, the library is a reasonable swap, with `maxWidthOrHeight: 2576` and the PNG/JPEG rule applied by the caller.

## Changes this implies in today's code

- `apiChat.ts`:
  - `MAX_EDGE = 1568` becomes 2576. The comment saying larger images "would be resized server-side anyway" is out of date for Haiku 5.5.
  - `imageBlock` calls `shrinkImage` instead of drawing on a canvas and calling `toDataURL` on the main thread.
  - In the cloud version the assistant runs on the server (`CLOUD_PWA_PLAN.md`, phase 2c), so `imageBlock` goes away. The browser shrinks and uploads, and the worker sends Claude a presigned link to that same S3 copy. The rule doesn't change: one shrink, and the same output stored and read by Claude.
- `Composer.tsx` / `api.ts`: shrink images when they're attached. The import then uploads the shrunk blob, which today is the untouched original posted to `/api/imports`, and later goes to S3 with a presigned URL.
- `ProposalCard.tsx`: source thumbnails load the shrunk copy, which is far smaller than today's originals.

## Related, not part of this decision

These are attachment-size issues found in the same review. They're tracked in the plan, not here:
- PDFs are sent to Claude with no size or page check.
- Attachments stay in the chat history and are sent again on every tool round.
