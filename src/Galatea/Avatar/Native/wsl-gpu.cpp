/* WSL only: query the installed DXCore runtime; no vendor-name heuristics. */
#include "gpu-selection.h"
#include <dlfcn.h>
#include <cstdio>
#include <cstdlib>
#define INITGUID
#include <wsl/winadapter.h>
#include <directx/dxcore_interface.h>

extern "C" void avatar_wsl_retain_gpu_runtime(void) {
  if (!getenv("WSL_DISTRO_NAME")) return;
  // Mesa can unload D3D12 while pthread cleanup still holds its TLS destructor.
  // Retain the code until process exit; GPU objects are still released normally.
  void *library = dlopen("libd3d12core.so", RTLD_LAZY | RTLD_NOLOAD | RTLD_NODELETE);
  if (library) dlclose(library);
}

extern "C" int avatar_wsl_choose_gpu(const char *selector, char *name,
                                      size_t capacity, int *discrete) {
  void *library = dlopen("libdxcore.so", RTLD_NOW | RTLD_LOCAL);
  if (!library) return 0;
  using Create = HRESULT (*)(REFIID, void **);
  auto create = reinterpret_cast<Create>(dlsym(library, "DXCoreCreateAdapterFactory"));
  IDXCoreAdapterFactory *factory = nullptr;
  IDXCoreAdapterList *list = nullptr;
  int best = -1;
  if (create && SUCCEEDED(create(IID_IDXCoreAdapterFactory,
                                reinterpret_cast<void **>(&factory))) &&
      SUCCEEDED(factory->CreateAdapterList(1, &DXCORE_ADAPTER_ATTRIBUTE_D3D12_GRAPHICS,
                    IID_IDXCoreAdapterList, reinterpret_cast<void **>(&list)))) {
    for (uint32_t i = 0; i < list->GetAdapterCount(); ++i) {
      IDXCoreAdapter *adapter = nullptr;
      if (FAILED(list->GetAdapter(i, IID_IDXCoreAdapter,
                                 reinterpret_cast<void **>(&adapter)))) continue;
      bool hardware = false, integrated = true;
      size_t size = 0;
      bool valid = adapter->IsValid() &&
        SUCCEEDED(adapter->GetProperty(DXCoreAdapterProperty::IsHardware, sizeof(hardware), &hardware)) && hardware &&
        SUCCEEDED(adapter->GetProperty(DXCoreAdapterProperty::IsIntegrated, sizeof(integrated), &integrated)) &&
        SUCCEEDED(adapter->GetPropertySize(DXCoreAdapterProperty::DriverDescription, &size)) &&
        size > 1 && size <= capacity;
      if (valid) {
        char *description = static_cast<char *>(calloc(size, 1));
        if (description && SUCCEEDED(adapter->GetProperty(DXCoreAdapterProperty::DriverDescription, size, description)) &&
            description[size - 1] == '\0') {
          bool matches = gpu_keyword(selector, "auto") ||
            (gpu_keyword(selector, "discrete") ? !integrated :
             gpu_name_contains(description, strlen(description), selector));
          int score = integrated ? 0 : 1;
          if (matches && score > best) {
            best = score;
            snprintf(name, capacity, "%s", description);
            *discrete = !integrated;
          }
        }
        free(description);
      }
      adapter->Release();
    }
  }
  if (list) list->Release();
  if (factory) factory->Release();
  dlclose(library);
  return best >= 0;
}
