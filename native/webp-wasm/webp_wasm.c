// A WebAssembly reactor around libwebp's still-image decoder, for Images' Paranoid Mode.
// Built by scripts/Build-WebpWasm.ps1 with wasi-sdk. The host copies the file's bytes into the
// module's own memory, asks for BGRA pixels and copies them back out; the module is given no
// files, no network and no clock, so a decoder memory bug stays inside its linear memory.

#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>

#include "src/webp/decode.h"

#define EXPORT(name) __attribute__((export_name(name)))

EXPORT("wd_malloc") void* wd_malloc(size_t size) { return malloc(size); }

EXPORT("wd_free") void wd_free(void* pointer) { free(pointer); }

// Writes width, height and whether the file is animated; returns 0 when it isn't a WebP file.
EXPORT("wd_info") int wd_info(const uint8_t* data, size_t size, int* width, int* height, int* animated) {
  WebPBitstreamFeatures features;
  if (WebPGetFeatures(data, size, &features) != VP8_STATUS_OK) return 0;
  *width = features.width;
  *height = features.height;
  *animated = features.has_animation;
  return 1;
}

// Decodes a still WebP to straight (not premultiplied) BGRA; free the result with wd_free.
EXPORT("wd_decode") uint8_t* wd_decode(const uint8_t* data, size_t size, int* width, int* height) {
  return WebPDecodeBGRA(data, size, width, height);
}

EXPORT("wd_version") int wd_version(void) { return WebPGetDecoderVersion(); }
