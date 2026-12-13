#ifndef GALATEA_GPU_SELECTION_H
#define GALATEA_GPU_SELECTION_H
#include <stddef.h>
#include <string.h>

/* Locale-independent ASCII folding preserves UTF-8 bytes outside ASCII. */
static inline unsigned char gpu_fold(unsigned char c) {
  return c >= 'A' && c <= 'Z' ? c + ('a' - 'A') : c;
}
static inline int gpu_name_contains(const char *name, size_t length,
                                    const char *query) {
  size_t n = strlen(query);
  if (!n || n > length) return 0;
  for (size_t i = 0; i <= length - n; ++i) {
    size_t j = 0;
    while (j < n && gpu_fold((unsigned char)name[i+j]) ==
                       gpu_fold((unsigned char)query[j])) ++j;
    if (j == n) return 1;
  }
  return 0;
}
static inline int gpu_keyword(const char *selector, const char *keyword) {
  return strlen(selector) == strlen(keyword) &&
         gpu_name_contains(selector, strlen(selector), keyword);
}

#ifdef __cplusplus
extern "C" {
#endif
/* Returns 1 when DXCore identifies a matching hardware adapter, otherwise 0.
 * Names are complete, nul-terminated driver descriptions. No environment writes. */
int avatar_wsl_choose_gpu(const char *selector, char *name, size_t capacity,
                          int *discrete);
/* Keep already-loaded WSL runtime code valid for thread-exit callbacks.
 * This loads no library and changes no environment settings. */
void avatar_wsl_retain_gpu_runtime(void);
#ifdef __cplusplus
}
#endif
#endif
