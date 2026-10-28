/* Optional Unix hardware check. Join includes native thread-local destructors. */
#include <pthread.h>
#include <stdio.h>

typedef struct Renderer Renderer;
extern Renderer *avatar_gpu_create_selected(const char *, int, int,
                                            const char *, char *, int);
extern void avatar_gpu_destroy(Renderer *);

typedef struct {
  const char *shaders;
  const char *gpu;
  int succeeded;
} Check;

static void *run(void *argument) {
  Check *check = argument;
  char error[4096] = "";
  Renderer *renderer = avatar_gpu_create_selected(
      check->shaders, 0, 1, check->gpu, error, sizeof(error));
  if (!renderer) {
    fprintf(stderr, "Renderer creation failed: %s\n", error);
    return NULL;
  }
  avatar_gpu_destroy(renderer);
  check->succeeded = 1;
  return NULL;
}

int main(int argc, char **argv) {
  if (argc < 2 || argc > 3) {
    fprintf(stderr, "Usage: check-lifetime SHADER_DIRECTORY [GPU_SELECTOR]\n");
    return 2;
  }
  for (int attempt = 0; attempt < 2; ++attempt) {
    Check check = {argv[1], argc == 3 ? argv[2] : "auto", 0};
    pthread_t thread;
    if (pthread_create(&thread, NULL, run, &check) != 0 ||
        pthread_join(thread, NULL) != 0 || !check.succeeded)
      return 1;
  }
  puts("PASS: renderer destruction and native thread exit");
  return 0;
}
