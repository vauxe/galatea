/* Optional Unix hardware check. Join includes native thread-local destructors. */
#include <pthread.h>
#include "check-assets.h"

extern const char *avatar_gpu_description(Renderer *);
extern const char *avatar_gpu_error(Renderer *);
extern void avatar_gpu_destroy(Renderer *);
extern int avatar_gpu_lighting(Renderer *, const float *);

typedef struct {
  const char *shaders;
  const char *studio;
  const char *gpu;
  int succeeded;
} Check;

static void *run(void *argument) {
  Check *check = argument;
  char error[4096] = "";
  AvatarAsset assets[AVATAR_ASSET_COUNT] = {0};
  if (!read_assets(assets, check->shaders, check->studio)) { free_assets(assets); return NULL; }
  Renderer *renderer = avatar_gpu_create_from_assets_v2(
      assets, AVATAR_ASSET_COUNT, 0, 1, check->gpu, error, sizeof(error));
  /* Exercise deferred studio upload after every caller buffer has been invalidated. */
  for (int i = 0; i < AVATAR_ASSET_COUNT; i++) memset((void *)assets[i].data, 0xff, assets[i].size);
  free_assets(assets);
  if (!renderer) {
    fprintf(stderr, "Renderer creation failed: %s\n", error);
    return NULL;
  }
  float lighting[16] = {-0.35f,0.45f,-0.82f,1.1f,0.4f,0.08f,0.65f,1.f,
                              0.f,1.f,0.f,2.f,0.9f,0.2f,0.f,0.f};
  int lit = avatar_gpu_lighting(renderer, lighting);
  if(lit) {
    lighting[13]=0.f;
    lit=avatar_gpu_lighting(renderer,lighting);
  }
  if(lit) { lighting[6]=0.f;lit=avatar_gpu_lighting(renderer,lighting); }
  if(lit) { lighting[6]=0.65f;lighting[13]=0.2f;lit=avatar_gpu_lighting(renderer,lighting); }
  if (lit) printf("Adapter: %s\n", avatar_gpu_description(renderer));
  else fprintf(stderr, "Studio lighting transition failed: %s\n", avatar_gpu_error(renderer));
  avatar_gpu_destroy(renderer);
  check->succeeded = lit;
  return NULL;
}

int main(int argc, char **argv) {
  if (argc < 3 || argc > 4) {
    fprintf(stderr, "Usage: check-lifetime SHADER_DIRECTORY STUDIO_BIN [GPU_SELECTOR]\n");
    return 2;
  }
  for (int attempt = 0; attempt < 2; ++attempt) {
    Check check = {argv[1], argv[2], argc == 4 ? argv[3] : NULL, 0};
    pthread_t thread;
    if (pthread_create(&thread, NULL, run, &check) != 0 ||
        pthread_join(thread, NULL) != 0 || !check.succeeded)
      return 1;
  }
  puts("PASS: renderer destruction and native thread exit");
  return 0;
}
