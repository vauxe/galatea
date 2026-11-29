/* Device callback state. Callback userdata is a non-reused token, never an owner pointer. */
#ifndef GALATEA_GPU_DEVICE_H
#define GALATEA_GPU_DEVICE_H
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <webgpu/webgpu.h>
#ifdef _WIN32
#include <windows.h>
typedef SRWLOCK DeviceMutex;
#define DEVICE_MUTEX_INIT SRWLOCK_INIT
static void device_mutex_lock(DeviceMutex *gate) { AcquireSRWLockExclusive(gate); }
static void device_mutex_unlock(DeviceMutex *gate) { ReleaseSRWLockExclusive(gate); }
#else
#include <pthread.h>
typedef pthread_mutex_t DeviceMutex;
#define DEVICE_MUTEX_INIT PTHREAD_MUTEX_INITIALIZER
static void device_mutex_lock(DeviceMutex *gate) { pthread_mutex_lock(gate); }
static void device_mutex_unlock(DeviceMutex *gate) { pthread_mutex_unlock(gate); }
#endif

typedef enum { DEVICE_CREATING, DEVICE_READY, DEVICE_FAILED, DEVICE_CLOSING } DevicePhase;
typedef struct DeviceState {
  atomic_int phase;
  atomic_bool failed;
  char error[4096];
  WGPUDevice requested_device;
  uintptr_t token;
  struct DeviceState *next;
} DeviceState;

/* Only registration and callbacks use this gate; the rendering path never does. */
static DeviceMutex device_registry_gate = DEVICE_MUTEX_INIT;
static DeviceMutex device_error_gate = DEVICE_MUTEX_INIT;
static DeviceState *device_registry;
static uintptr_t device_next_token = 1;
static void device_registry_lock(void) {
  device_mutex_lock(&device_registry_gate);
}
static void device_registry_unlock(void) {
  device_mutex_unlock(&device_registry_gate);
}
static int device_state_fail(DeviceState *state, const char *message) {
  device_mutex_lock(&device_error_gate);
  if (!atomic_load(&state->failed))
    snprintf(state->error, sizeof(state->error), "%s", message);
  atomic_store(&state->failed, 1);
  atomic_store(&state->phase, DEVICE_FAILED);
  device_mutex_unlock(&device_error_gate);
  return 0;
}
static int device_state_init(DeviceState *state) {
  atomic_init(&state->phase, DEVICE_CREATING);
  atomic_init(&state->failed, 0);
  state->error[0] = '\0';
  device_registry_lock();
  if (!device_next_token) {
    device_registry_unlock();
    return device_state_fail(state, "Device callback token space exhausted.");
  }
  state->token = device_next_token++;
  state->next = device_registry;
  device_registry = state;
  device_registry_unlock();
  return 1;
}
/* Lookup and use must both occur under the registry gate. */
static DeviceState *device_state_find(void *token) {
  for (DeviceState *state = device_registry; state; state = state->next)
    if (state->token == (uintptr_t)token) return state;
  return NULL;
}
static void device_state_close(DeviceState *state) {
  device_registry_lock();
  DeviceState **link = &device_registry;
  while (*link && *link != state) link = &(*link)->next;
  if (*link) *link = state->next;
  atomic_store(&state->phase, DEVICE_CLOSING);
  device_registry_unlock();
}
static void device_error(WGPUDevice const *device, WGPUErrorType type,
                         WGPUStringView message, void *a, void *b) {
  (void)device; (void)type; (void)b;
  char text[4096];
  snprintf(text, sizeof(text), "%.*s", (int)message.length, message.data);
  device_registry_lock();
  DeviceState *state = device_state_find(a);
  if (state) device_state_fail(state, text);
  device_registry_unlock();
}
static void device_lost(WGPUDevice const *device, WGPUDeviceLostReason reason,
                        WGPUStringView message, void *a, void *b) {
  (void)device; (void)b;
  char text[4096];
  snprintf(text, sizeof(text), "GPU device lost (%u): %.*s", (unsigned)reason,
           (int)message.length, message.data);
  device_registry_lock();
  DeviceState *state = device_state_find(a);
  /* Normal destruction first unregisters. Any loss while registered is a failure. */
  if (state) device_state_fail(state, text);
  device_registry_unlock();
}
static void device_requested(WGPURequestDeviceStatus status, WGPUDevice device,
                             WGPUStringView message, void *a, void *b) {
  (void)b;
  char text[4096];
  int adopted = 0;
  device_registry_lock();
  DeviceState *state = device_state_find(a);
  if (state) {
    state->requested_device = device;
    adopted = 1;
    if (atomic_load(&state->phase) != DEVICE_CREATING) {
      /* Preserve an earlier failure; the owner releases the returned device. */
    } else if (status == WGPURequestDeviceStatus_Success && device) {
      atomic_store(&state->phase, DEVICE_READY);
    } else {
      snprintf(text, sizeof(text), "Device creation: %.*s", (int)message.length, message.data);
      device_state_fail(state, text);
    }
  }
  device_registry_unlock();
  /* Request callbacks use AllowProcessEvents. Re-entry is permitted there.
   * The pinned native version invokes requests synchronously, before close is possible. */
  if (device && !adopted) {
    wgpuDeviceDestroy(device);
    wgpuDeviceRelease(device);
  }
}
#endif
