#ifndef GALATEA_CHECK_ASSETS_H
#define GALATEA_CHECK_ASSETS_H
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "../../src/Galatea.App/Avatar/Native/avatar-assets.h"

static void free_assets(AvatarAsset assets[AVATAR_ASSET_COUNT]) {
  for (int i = 0; i < AVATAR_ASSET_COUNT; i++) free((void *)assets[i].data);
}

static int read_assets(AvatarAsset assets[AVATAR_ASSET_COUNT], const char *directory, const char *studio) {
  static const char *const names[] = {
    "scene.wgsl", "bloom.wgsl", "adaptive.wgsl", "resolve.wgsl", "skinning.wgsl",
    "stage-visuals.wgsl", "glyphs.bin", "studio.bin"
  };
  for (int i = 0; i < AVATAR_ASSET_COUNT; i++) {
    char path[4096];
    if (snprintf(path, sizeof(path), "%s/%s", directory, names[i]) >= (int)sizeof(path)) return 0;
    const char *source = !strcmp(names[i], "studio.bin") ? studio : path;
    FILE *file = fopen(source, "rb");
    if (!file) { perror(source); return 0; }
    long size = fseek(file, 0, SEEK_END) ? -1 : ftell(file);
    rewind(file);
    unsigned char *data = size > 0 && size <= 1048576 ? malloc((size_t)size) : NULL;
    int ok = data && fread(data, 1, (size_t)size, file) == (size_t)size;
    fclose(file);
    if (!ok) { free(data); fprintf(stderr, "Invalid fixture: %s\n", source); return 0; }
    assets[i] = (AvatarAsset){names[i], data, (size_t)size};
  }
  return 1;
}
#endif
