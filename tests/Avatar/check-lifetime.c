/* Optional Unix hardware check. Join includes native thread-local destructors. */
#include <pthread.h>
#include <stdio.h>

typedef struct Renderer Renderer;
extern Renderer *avatar_gpu_create(const char *, int, int,
                                      const char *, char *, int);
extern const char *avatar_gpu_description(Renderer *);
extern const char *avatar_gpu_error(Renderer *);
extern void avatar_gpu_destroy(Renderer *);
extern int avatar_gpu_lighting(Renderer *, const float *);

typedef struct {
  const char *shaders;
  const char *gpu;
  int succeeded;
} Check;

static void *run(void *argument) {
  Check *check = argument;
  char error[4096] = "";
  Renderer *renderer = avatar_gpu_create(
      check->shaders, 0, 1, check->gpu, error, sizeof(error));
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
  if (argc < 2 || argc > 3) {
    fprintf(stderr, "Usage: check-lifetime SHADER_DIRECTORY [GPU_SELECTOR]\n");
    return 2;
  }
  for (int attempt = 0; attempt < 2; ++attempt) {
    Check check = {argv[1], argc == 3 ? argv[2] : NULL, 0};
    pthread_t thread;
    if (pthread_create(&thread, NULL, run, &check) != 0 ||
        pthread_join(thread, NULL) != 0 || !check.succeeded)
      return 1;
  }
  puts("PASS: renderer destruction and native thread exit");
  return 0;
}
