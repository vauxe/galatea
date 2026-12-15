#ifndef GALATEA_AVATAR_ASSETS_H
#define GALATEA_AVATAR_ASSETS_H
#include <stddef.h>

#define AVATAR_ASSET_COUNT 9

/* All names and byte ranges are borrowed only for the duration of create. */
typedef struct AvatarAsset {
  const char *name;
  const unsigned char *data;
  size_t size;
} AvatarAsset;

typedef struct Renderer Renderer;
#ifdef __cplusplus
extern "C" {
#endif
/* The entry point version covers assets, visual options and frame submission. */
Renderer *avatar_gpu_create_from_assets_v4(const AvatarAsset *assets, int asset_count,
    int textures, int materials, const char *selection, char *error, int capacity);
#ifdef __cplusplus
}
#endif
#endif
