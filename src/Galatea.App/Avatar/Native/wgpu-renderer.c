/* Local C ABI over wgpu-native 29.0.1.1. No window or terminal dependencies. */
#define _POSIX_C_SOURCE 200809L
#include <math.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <webgpu/wgpu.h>
#include "gpu-selection.h"
#include "gpu-device.h"
#include "glyph-atlas.h"
#include "studio-format.h"
#ifdef _WIN32
#include <windows.h>
#define API __declspec(dllexport)
#else
#define API __attribute__((visibility("default")))
#endif
#define DROP(kind, x)                                                          \
  do {                                                                         \
    if (x) {                                                                   \
      wgpu##kind##Release(x);                                                  \
      (x) = NULL;                                                              \
    }                                                                          \
  } while (0)
#define S(s) ((WGPUStringView){s, WGPU_STRLEN})
typedef struct {
  WGPUTexture texture;
  WGPUTextureView view;
  float alpha_min, alpha_max;
} Texture;
typedef struct {
  int first, count, texture, sphere, toon;
  float diffuse[4];
  float data[52];
  Texture roughness;
  WGPUBuffer buffer;
  WGPUBindGroup group;
} Material;
/* A callback owns one reference independently of the renderer and mapped buffer.
 * Cancellation may release the renderer's reference before the callback fires. */
typedef struct {
  atomic_int references, state; /* 0 pending, 1 ready, -1 failed */
  char error[4096];
} Readback;
static void release_readback(Readback *readback) {
  if (atomic_fetch_sub(&readback->references, 1) == 1) free(readback);
}
static double monotonic_seconds(void) {
#ifdef _WIN32
  LARGE_INTEGER counter, frequency;
  QueryPerformanceCounter(&counter); QueryPerformanceFrequency(&frequency);
  return (double)counter.QuadPart / (double)frequency.QuadPart;
#else
  struct timespec time;
  clock_gettime(CLOCK_MONOTONIC, &time);
  return (double)time.tv_sec + (double)time.tv_nsec / 1e9;
#endif
}
static void yield_readback(void) {
#ifdef _WIN32
  SwitchToThread();
#else
  struct timespec delay = {0, 50000};
  nanosleep(&delay, NULL);
#endif
}
typedef enum { ShadowOff, ShadowFiltered, ShadowSoft, ShadowArea8 = 8, ShadowArea16 = 16 } ShadowMode;
typedef struct {
  WGPUInstance instance;
  WGPUAdapter adapter;
  WGPUDevice device;
  WGPUQueue queue;
  WGPURenderPipeline scene, translucent, transparent_pick, shadow_pipeline;
  WGPUShaderModule shadow_shader;
  WGPUPipelineLayout scene_layout, shadow_layout;
  WGPUComputePipeline resolve, adaptive, skinning;
  WGPUBuffer rest_vertices, morphs, pose;
  WGPUBindGroup skinning_group;
  int bone_count, pose_count, pose_ready;
  WGPUPipelineLayout adaptive_layout;
  WGPUBuffer vertices, indices, uniform, options, glyphs, cells, anchors,
      resolved, staging;
  WGPUBindGroup scene_group, adaptive_group, shadow_group;
  WGPUSampler sampler, shadow_sampler, environment_sampler;
  Texture shadow, shadow_depth_color, environment, environment_brdf;
  float lighting[16];
  WGPUTextureView shadow_layers[16];
  int shadow_layer_count, is_gl;
  ShadowMode shadow_mode;
  int environment_ready;
  char asset_directory[4096];
  int studio;
  Texture *textures;
  Material *materials;
  Texture color, picking, depth, geometry, accumulation, revealage;
  Texture color_msaa, depth_msaa, accumulation_msaa, revealage_msaa;
  int texture_count, material_count, vertex_count, index_count, width, height,
      history, output_mode; /* 0 cells, 1 diagnostic cells and pixels, 2 pixels */
  WGPULimits limits;
  size_t staging_size, glyph_bytes;
  Readback *readback;
#ifdef _WIN32
  HANDLE readback_timer;
#endif
  float anisotropy;
  DeviceState lifecycle;
  char description[512];
} Renderer;
static int fail(Renderer *r, const char *msg) {
  return device_state_fail(&r->lifecycle, msg);
}
static void mapped(WGPUMapAsyncStatus status, WGPUStringView message, void *a,
                   void *b) {
  (void)b;
  Readback *readback = a;
  if (status != WGPUMapAsyncStatus_Success)
    snprintf(readback->error, sizeof(readback->error), "Readback: %.*s",
             (int)message.length, message.data);
  atomic_store(&readback->state, status == WGPUMapAsyncStatus_Success ? 1 : -1);
  release_readback(readback);
}
static Readback *map_readback(Renderer *r, WGPUBuffer staging, size_t size) {
  Readback *readback = calloc(1, sizeof(*readback));
  if (!readback) { fail(r, "Readback allocation failed."); return NULL; }
  atomic_init(&readback->references, 2);
  atomic_init(&readback->state, 0);
  wgpuBufferMapAsync(staging, WGPUMapMode_Read, 0, size,
    (WGPUBufferMapCallbackInfo){.mode=WGPUCallbackMode_AllowSpontaneous,
      .callback=mapped, .userdata1=readback});
  return readback;
}
static int poll_readback(Renderer *r, Readback *readback) {
  wgpuDevicePoll(r->device, 0, NULL);
  if (atomic_load(&r->lifecycle.failed)) return -1;
  int state = atomic_load(&readback->state);
  if (state < 0) fail(r, readback->error);
  return state;
}
API void avatar_gpu_cancel_cells(Renderer *r) {
  if (r->readback) {
    wgpuBufferUnmap(r->staging);
    release_readback(r->readback);
    r->readback = NULL;
    r->history = 0;
  }
}

static unsigned char *file_data(Renderer *r, const char *directory,
                                const char *name, size_t *size) {
  char path[4096];
  if (snprintf(path, sizeof(path), "%s/%s", directory, name) >=
      (int)sizeof(path)) {
    fail(r, "Asset path too long.");
    return NULL;
  }
  FILE *f;
#ifdef _WIN32
  wchar_t wide[4096];
  if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, wide,
                           4096)) {
    fail(r, "Invalid UTF-8 asset path.");
    return NULL;
  }
  f = _wfopen(wide, L"rb");
#else
  f = fopen(path, "rb");
#endif
  if (!f) {
    snprintf(path, sizeof(path), "Missing GPU asset: %s", name);
    fail(r, path);
    return NULL;
  }
  if (fseek(f, 0, SEEK_END)) {
    fclose(f);
    fail(r, "Asset is not seekable.");
    return NULL;
  }
  long n = ftell(f);
  if (n < 1 || n > 1048576) {
    fclose(f);
    fail(r, "GPU asset exceeds 1 MiB or is empty.");
    return NULL;
  }
  rewind(f);
  unsigned char *p = malloc((size_t)n + 1);
  if (!p) {
    fclose(f);
    fail(r, "Asset allocation failed.");
    return NULL;
  }
  size_t got = fread(p, 1, (size_t)n, f);
  fclose(f);
  if (got != (size_t)n) {
    free(p);
    fail(r, "Asset read failed.");
    return NULL;
  }
  p[n] = 0;
  *size = (size_t)n;
  return p;
}
static WGPUShaderModule shader(Renderer *r, const char *directory,
                               const char *name) {
  size_t n;
  unsigned char *p = file_data(r, directory, name, &n);
  if (!p)
    return NULL;
  WGPUShaderSourceWGSL source = WGPU_SHADER_SOURCE_WGSL_INIT;
  source.code = (WGPUStringView){(char *)p, n};
  WGPUShaderModuleDescriptor d = WGPU_SHADER_MODULE_DESCRIPTOR_INIT;
  d.nextInChain = &source.chain;
  d.label = S(name);
  WGPUShaderModule result = wgpuDeviceCreateShaderModule(r->device, &d);
  free(p);
  return result;
}
static WGPUBuffer buffer(Renderer *r, size_t size, WGPUBufferUsage usage,
                         const void *data) {
  WGPUBufferDescriptor d = WGPU_BUFFER_DESCRIPTOR_INIT;
  d.size = size;
  d.usage = usage;
  WGPUBuffer b = wgpuDeviceCreateBuffer(r->device, &d);
  if (data && b)
    wgpuQueueWriteBuffer(r->queue, b, 0, data, size);
  return b;
}
static Texture texture_samples(Renderer *r, int w, int h, int levels,
                       WGPUTextureFormat format, WGPUTextureUsage usage, unsigned samples) {
  WGPUTextureDescriptor d = WGPU_TEXTURE_DESCRIPTOR_INIT;
  d.size = (WGPUExtent3D){(uint32_t)w, (uint32_t)h, 1};
  d.format = format;
  d.usage = usage;
  d.mipLevelCount = levels;
  d.sampleCount = samples;
  Texture t = {.texture=wgpuDeviceCreateTexture(r->device, &d), .alpha_min=0.f, .alpha_max=1.f};
  if (t.texture)
    t.view = wgpuTextureCreateView(t.texture, NULL);
  return t;
}
static Texture texture(Renderer *r, int w, int h, int levels,
                       WGPUTextureFormat format, WGPUTextureUsage usage) {
  return texture_samples(r,w,h,levels,format,usage,1);
}
static void free_texture(Texture *t) {
  DROP(TextureView, t->view);
  DROP(Texture, t->texture);
}
static WGPURenderPipeline pipeline(Renderer *, WGPUShaderModule, int, float);
/* One selected mode owns its targets and pipeline. Disabled bindings use 1x1 placeholders. */
static int prepare_shadow(Renderer *r, ShadowMode mode) {
  if(r->shadow.view && r->shadow_mode==mode) return 1;
  int layers=mode>=ShadowArea8?(int)mode:1;
  int size=mode==ShadowOff?1:2048, raw_size=mode==ShadowSoft?2048:1;
  WGPUTextureDescriptor descriptor=WGPU_TEXTURE_DESCRIPTOR_INIT;
  // Only GL needs a spare backing layer for one-layer depth-array sampling.
  descriptor.size=(WGPUExtent3D){size,size,(uint32_t)(r->is_gl && layers==1?2:layers)};
  descriptor.format=WGPUTextureFormat_Depth32Float;
  descriptor.usage=WGPUTextureUsage_RenderAttachment|WGPUTextureUsage_TextureBinding;
  Texture next={.texture=wgpuDeviceCreateTexture(r->device,&descriptor)};
  Texture raw=texture(r,raw_size,raw_size,1,WGPUTextureFormat_RGBA8Unorm,
      WGPUTextureUsage_TextureBinding|(mode==ShadowSoft?WGPUTextureUsage_RenderAttachment:0));
  WGPURenderPipeline next_pipeline=mode==ShadowOff?NULL:
      pipeline(r,r->shadow_shader,mode==ShadowSoft?5:4,mode>=ShadowArea8?0.f:2.5f);
  WGPUTextureView layer_views[16]={0};
  WGPUTextureViewDescriptor view=WGPU_TEXTURE_VIEW_DESCRIPTOR_INIT;
  view.dimension=WGPUTextureViewDimension_2DArray;view.arrayLayerCount=layers;
  if(next.texture) next.view=wgpuTextureCreateView(next.texture,&view);
  view.dimension=WGPUTextureViewDimension_2D;view.arrayLayerCount=1;
  for(int i=0;i<layers && next.view && mode!=ShadowOff;i++) {
    view.baseArrayLayer=i;layer_views[i]=wgpuTextureCreateView(next.texture,&view);
  }
  int complete=next.view && raw.view && (mode==ShadowOff || next_pipeline);
  for(int i=0;i<layers && mode!=ShadowOff;i++) complete=complete && layer_views[i];
  if(!complete || atomic_load(&r->lifecycle.failed)) {
    for(int i=0;i<layers;i++) DROP(TextureView,layer_views[i]);
    DROP(RenderPipeline,next_pipeline);
    free_texture(&raw);free_texture(&next);
    return fail(r,"Shadow resource allocation failed.");
  }
  DROP(BindGroup,r->shadow_group);
  for(int i=0;i<16;i++) DROP(TextureView,r->shadow_layers[i]);
  DROP(RenderPipeline,r->shadow_pipeline);r->shadow_pipeline=next_pipeline;
  free_texture(&r->shadow);r->shadow=next;
  free_texture(&r->shadow_depth_color);r->shadow_depth_color=raw;
  memcpy(r->shadow_layers,layer_views,sizeof(layer_views));
  r->shadow_layer_count=mode==ShadowOff?0:layers;r->shadow_mode=mode;
  return 1;
}

static void clear_targets(Renderer *r) {
  DROP(BindGroup, r->adaptive_group);
  free_texture(&r->color);
  free_texture(&r->picking);
  free_texture(&r->depth);
  free_texture(&r->geometry);
  free_texture(&r->accumulation);
  free_texture(&r->revealage);
  free_texture(&r->color_msaa);
  free_texture(&r->depth_msaa);
  free_texture(&r->accumulation_msaa);
  free_texture(&r->revealage_msaa);
  DROP(Buffer, r->cells);
  DROP(Buffer, r->anchors);
  DROP(Buffer, r->resolved);
  DROP(Buffer, r->staging);
  r->width = r->height = r->history = 0;
  r->staging_size = 0;
}
API void avatar_gpu_destroy(Renderer *r) {
  if (!r)
    return;
#ifdef __linux__
  avatar_wsl_retain_gpu_runtime();
#endif
  device_state_close(&r->lifecycle);
  if (!r->device) r->device = r->lifecycle.requested_device;
  r->lifecycle.requested_device = NULL;
  avatar_gpu_cancel_cells(r);
#ifdef _WIN32
  if(r->readback_timer) CloseHandle(r->readback_timer);
#endif
  clear_targets(r);
  for (int i = 0; r->materials && i < r->material_count; i++) {
    DROP(BindGroup, r->materials[i].group);
    DROP(Buffer, r->materials[i].buffer);
    free_texture(&r->materials[i].roughness);
  }
  for (int i = 0; r->textures && i <= r->texture_count; i++)
    free_texture(&r->textures[i]);
  DROP(BindGroup, r->scene_group);
  DROP(BindGroup, r->shadow_group);
  for(int i=0;i<16;i++) DROP(TextureView,r->shadow_layers[i]);
  free_texture(&r->shadow);
  free_texture(&r->shadow_depth_color);
  free_texture(&r->environment);
  free_texture(&r->environment_brdf);
  DROP(Sampler, r->shadow_sampler);
  DROP(Sampler, r->environment_sampler);
  DROP(BindGroup, r->skinning_group);
  DROP(Buffer, r->rest_vertices);
  DROP(Buffer, r->morphs);
  DROP(Buffer, r->pose);
  r->pose_ready = 0;
  DROP(Buffer, r->vertices);
  DROP(Buffer, r->indices);
  DROP(Buffer, r->uniform);
  DROP(Buffer, r->options);
  DROP(Buffer, r->glyphs);
  DROP(RenderPipeline, r->scene);
  DROP(RenderPipeline, r->translucent);
  DROP(RenderPipeline, r->transparent_pick);
  DROP(RenderPipeline, r->shadow_pipeline);
  DROP(ShaderModule, r->shadow_shader);
  DROP(PipelineLayout, r->scene_layout);
  DROP(PipelineLayout, r->shadow_layout);
  DROP(ComputePipeline, r->skinning);
  DROP(ComputePipeline, r->resolve);
  DROP(ComputePipeline, r->adaptive);
  DROP(PipelineLayout, r->adaptive_layout);
  DROP(Sampler, r->sampler);
  DROP(Queue, r->queue);
  if (r->device)
    wgpuDeviceDestroy(r->device);
  DROP(Device, r->device);
  DROP(Adapter, r->adapter);
  DROP(Instance, r->instance);
  free(r->textures);
  free(r->materials);
  free(r);
}
static WGPUBindGroup bind(Renderer *r, WGPUBindGroupLayout layout,
                          WGPUBindGroupEntry *entries, size_t count) {
  WGPUBindGroupDescriptor d = WGPU_BIND_GROUP_DESCRIPTOR_INIT;
  d.layout = layout;
  d.entries = entries;
  d.entryCount = count;
  return wgpuDeviceCreateBindGroup(r->device, &d);
}
static void bind_lighting(Renderer *r) {
  WGPUBindGroupEntry entries[6];
  for(int i=0;i<6;i++) { entries[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;entries[i].binding=i; }
  entries[0].textureView=r->shadow.view;entries[1].sampler=r->shadow_sampler;
  entries[2].textureView=r->environment.view;entries[3].sampler=r->environment_sampler;
  entries[4].textureView=r->environment_brdf.view;
  entries[5].textureView=r->shadow_depth_color.view;
  WGPUBindGroupLayout layout=wgpuRenderPipelineGetBindGroupLayout(r->scene,2);
  DROP(BindGroup,r->shadow_group);
  r->shadow_group=bind(r,layout,entries,6);DROP(BindGroupLayout,layout);
}
static void upload_half(Renderer *r,Texture *target,int level,int width,int height,const uint16_t *pixels) {
  WGPUTexelCopyTextureInfo destination=WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
  destination.texture=target->texture;destination.mipLevel=level;
  WGPUTexelCopyBufferLayout layout=WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
  layout.bytesPerRow=width*8;layout.rowsPerImage=height;
  WGPUExtent3D extent={(uint32_t)width,(uint32_t)height,1};
  wgpuQueueWriteTexture(r->queue,&destination,pixels,(size_t)width*height*8,&layout,&extent);
}
static int prepare_environment(Renderer *r) {
  if(r->environment_ready) return 1;
  size_t size=0;
  unsigned char *data=file_data(r,r->asset_directory,"studio.bin",&size);
  if(!data) return 0;
  if(!studio_data_decode(data,size)) {
    free(data);return fail(r,"Invalid studio reflection asset; rebuild avatar-native.");
  }
  uint16_t *pixels=(uint16_t *)(data+8);
  free_texture(&r->environment);free_texture(&r->environment_brdf);
  r->environment=texture(r,256,128,STUDIO_LEVELS,WGPUTextureFormat_RGBA16Float,WGPUTextureUsage_TextureBinding|WGPUTextureUsage_CopyDst);
  r->environment_brdf=texture(r,128,128,1,WGPUTextureFormat_RGBA16Float,WGPUTextureUsage_TextureBinding|WGPUTextureUsage_CopyDst);
  if(!r->environment.texture || !r->environment_brdf.texture || atomic_load(&r->lifecycle.failed)) {
    free(data);return fail(r,"Studio reflection texture allocation failed.");
  }
  size_t offset=0;
  for(int level=0;level<STUDIO_LEVELS;level++) {
    int width=256>>level,height=128>>level;
    upload_half(r,&r->environment,level,width,height,pixels+offset);
    offset+=(size_t)width*height*4;
  }
  upload_half(r,&r->environment_brdf,0,128,128,pixels+offset);
  free(data);bind_lighting(r);r->environment_ready=1;
  return !atomic_load(&r->lifecycle.failed);
}
// mode: 0 opaque MSAA, 2 weighted MSAA transparency, 3 picking, 4 depth shadow, 5 packed-depth shadow.
static WGPURenderPipeline pipeline(Renderer *r, WGPUShaderModule module, int mode, float shadow_bias) {
  WGPURenderPipelineDescriptor d = WGPU_RENDER_PIPELINE_DESCRIPTOR_INIT;
  d.layout = mode >= 4 ? r->shadow_layout : r->scene_layout;
  d.vertex.module = module;
  d.vertex.entryPoint = S(mode >= 4 ? "shadow_vertex" : "scene_vertex");
  WGPUVertexAttribute attributes[3] = {WGPU_VERTEX_ATTRIBUTE_INIT,
                                       WGPU_VERTEX_ATTRIBUTE_INIT,
                                       WGPU_VERTEX_ATTRIBUTE_INIT};
  for (int i = 0; i < 3; i++) {
    attributes[i].format =
        i == 2 ? WGPUVertexFormat_Float32x2 : WGPUVertexFormat_Float32x3;
    attributes[i].offset = (i == 0 ? 0 : i == 1 ? 3 : 6) * sizeof(float);
    attributes[i].shaderLocation = i;
  }
  WGPUVertexBufferLayout vertex = WGPU_VERTEX_BUFFER_LAYOUT_INIT;
  vertex.arrayStride = 32;
  vertex.attributeCount = 3;
  vertex.attributes = attributes;
  d.vertex.bufferCount = 1;
  d.vertex.buffers = &vertex;
  WGPUColorTargetState targets[2] = {WGPU_COLOR_TARGET_STATE_INIT, WGPU_COLOR_TARGET_STATE_INIT};
  targets[0].format = WGPUTextureFormat_RGBA16Float;
  targets[1].format = WGPUTextureFormat_RGBA16Uint;
  WGPUBlendState add = WGPU_BLEND_STATE_INIT, reveal = WGPU_BLEND_STATE_INIT;
  if (mode == 2) {
    targets[0].format = WGPUTextureFormat_RGBA16Float;
    targets[1].format = WGPUTextureFormat_R16Float;
    add.color.srcFactor = add.alpha.srcFactor = WGPUBlendFactor_One;
    add.color.dstFactor = add.alpha.dstFactor = WGPUBlendFactor_One;
    reveal.color.srcFactor = reveal.alpha.srcFactor = WGPUBlendFactor_Zero;
    reveal.color.dstFactor = reveal.alpha.dstFactor = WGPUBlendFactor_OneMinusSrc;
    targets[0].blend = &add;
    targets[1].blend = &reveal;
  }
  if (mode == 3) targets[0].format = WGPUTextureFormat_RGBA16Float;
  if (mode == 5) targets[0].format = WGPUTextureFormat_RGBA8Unorm;
  WGPUFragmentState fs = WGPU_FRAGMENT_STATE_INIT;
  fs.module = module;
  fs.entryPoint = S(mode == 2 ? "translucent_fragment" :
                    mode == 3 ? "picking_fragment" : mode == 4 ? "shadow_fragment" :
                    mode == 5 ? "shadow_depth_fragment" : "scene_fragment");
  fs.targetCount = mode == 4 ? 0 : mode == 0 || mode == 5 ? 1 : 2;
  fs.targets = mode == 4 ? NULL : targets;
  d.fragment = &fs;
  WGPUDepthStencilState depth = WGPU_DEPTH_STENCIL_STATE_INIT;
  depth.format = WGPUTextureFormat_Depth32Float;
  depth.depthWriteEnabled =
      mode == 2 ? WGPUOptionalBool_False : WGPUOptionalBool_True;
  depth.depthCompare = WGPUCompareFunction_Less;
  if (mode >= 4) {
    // Cover the fixed PCF footprint on sloped receiver planes without stochastic noise.
    depth.depthBias = 2;
    depth.depthBiasSlopeScale = shadow_bias;
  }
  d.depthStencil = &depth;
  // PMX uses clockwise front faces. Fragment passes apply each material's sidedness.
  d.primitive.frontFace = WGPUFrontFace_CW;
  d.multisample.count = mode >= 3 ? 1 : 4;
  return wgpuDeviceCreateRenderPipeline(r->device, &d);
}
static WGPUPipelineLayout scene_layout(Renderer *r, int shadows) {
  WGPUBindGroupLayoutEntry frame = WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
  frame.visibility = WGPUShaderStage_Vertex | WGPUShaderStage_Fragment;
  frame.buffer.type = WGPUBufferBindingType_Uniform;
  frame.buffer.minBindingSize = 144;
  WGPUBindGroupLayoutDescriptor desc = WGPU_BIND_GROUP_LAYOUT_DESCRIPTOR_INIT;
  desc.entryCount = 1; desc.entries = &frame;
  WGPUBindGroupLayout groups[3];
  groups[0] = wgpuDeviceCreateBindGroupLayout(r->device, &desc);
  WGPUBindGroupLayoutEntry material[6];
  for (int i = 0; i < 6; i++) {
    material[i] = (WGPUBindGroupLayoutEntry)WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
    material[i].binding = i;
    material[i].visibility = WGPUShaderStage_Fragment;
  }
  material[0].texture.sampleType = WGPUTextureSampleType_Float;
  material[0].texture.viewDimension = WGPUTextureViewDimension_2D;
  material[1].sampler.type = WGPUSamplerBindingType_Filtering;
  material[2].buffer.type = WGPUBufferBindingType_Uniform;
  material[2].buffer.minBindingSize = 208;
  for (int i=3;i<6;i++) {
    material[i].texture.sampleType = WGPUTextureSampleType_Float;
    material[i].texture.viewDimension = WGPUTextureViewDimension_2D;
  }
  desc.entryCount = 6; desc.entries = material;
  groups[1] = wgpuDeviceCreateBindGroupLayout(r->device, &desc);
  if (shadows) {
    WGPUBindGroupLayoutEntry entries[6];
    for (int i=0;i<6;i++) {
      entries[i]=(WGPUBindGroupLayoutEntry)WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
      entries[i].binding=i;entries[i].visibility=WGPUShaderStage_Fragment;
    }
    entries[0].texture.sampleType = WGPUTextureSampleType_Depth;
    entries[0].texture.viewDimension = WGPUTextureViewDimension_2DArray;
    entries[1].binding = 1;
    entries[1].sampler.type = WGPUSamplerBindingType_Comparison;
    entries[2].texture.sampleType = entries[4].texture.sampleType = WGPUTextureSampleType_Float;
    entries[2].texture.viewDimension = entries[4].texture.viewDimension = WGPUTextureViewDimension_2D;
    entries[3].sampler.type = WGPUSamplerBindingType_Filtering;
    entries[5].texture.sampleType = WGPUTextureSampleType_UnfilterableFloat;
    entries[5].texture.viewDimension = WGPUTextureViewDimension_2D;
    desc.entryCount = 6; desc.entries = entries;
    groups[2] = wgpuDeviceCreateBindGroupLayout(r->device, &desc);
  }
  WGPUPipelineLayoutDescriptor layout = WGPU_PIPELINE_LAYOUT_DESCRIPTOR_INIT;
  layout.bindGroupLayoutCount = shadows ? 3 : 2; layout.bindGroupLayouts = groups;
  WGPUPipelineLayout result = wgpuDeviceCreatePipelineLayout(r->device, &layout);
  DROP(BindGroupLayout, groups[0]); DROP(BindGroupLayout, groups[1]);
  if (shadows) DROP(BindGroupLayout, groups[2]);
  return result;
}
static WGPUPipelineLayout adaptive_layout(Renderer *r) {
  WGPUBindGroupLayoutEntry entries[11];
  for (int i=0;i<11;i++) {
    entries[i]=(WGPUBindGroupLayoutEntry)WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
    int binding = i < 9 ? i : i + 1;
    entries[i].binding=binding;
    entries[i].visibility=WGPUShaderStage_Compute;
    if (binding==0 || binding==1 || binding==7 || binding==8 || binding==10) {
      entries[i].texture.sampleType=binding==1?WGPUTextureSampleType_Uint:WGPUTextureSampleType_Float;
      entries[i].texture.viewDimension=WGPUTextureViewDimension_2D;
    } else {
      entries[i].buffer.type=(binding==3 || binding==11)?WGPUBufferBindingType_Uniform:
        binding==2?WGPUBufferBindingType_ReadOnlyStorage:WGPUBufferBindingType_Storage;
      if (binding==3) entries[i].buffer.minBindingSize=16;
      if (binding==11) entries[i].buffer.minBindingSize=144;
    }
  }
  WGPUBindGroupLayoutDescriptor desc=WGPU_BIND_GROUP_LAYOUT_DESCRIPTOR_INIT;
  desc.entryCount=11;desc.entries=entries;
  WGPUBindGroupLayout group=wgpuDeviceCreateBindGroupLayout(r->device,&desc);
  WGPUPipelineLayoutDescriptor pipeline=WGPU_PIPELINE_LAYOUT_DESCRIPTOR_INIT;
  pipeline.bindGroupLayoutCount=1;pipeline.bindGroupLayouts=&group;
  WGPUPipelineLayout result=wgpuDeviceCreatePipelineLayout(r->device,&pipeline);
  DROP(BindGroupLayout,group);
  return result;
}
API int avatar_gpu_texture(Renderer *r, int index, int width, int height,
                           const unsigned char *rgba);
API Renderer *avatar_gpu_create_selected(const char *directory, int textures,
                                int materials, const char *selection,
                                char *error, int capacity) {
  Renderer *r = calloc(1, sizeof(*r));
  if (!r) {
    snprintf(error, capacity, "Renderer allocation failed.");
    return NULL;
  }
  if (!device_state_init(&r->lifecycle)) goto failed;
  if(!directory || strlen(directory)>=sizeof(r->asset_directory)) {
    fail(r,"Invalid shader directory.");goto failed;
  }
  strcpy(r->asset_directory,directory);
  const char *selector = selection;
  char wsl_name[512] = "";
  int wsl_discrete = 0;
#ifdef __linux__
  if ((!selector || !selector[0]) && getenv("WSL_DISTRO_NAME"))
    selector = getenv("MESA_D3D12_DEFAULT_ADAPTER_NAME");
#endif
  if (!selector || !selector[0]) selector = "auto";
  if (strlen(selector) >= sizeof(wsl_name)) {
    fail(r, "GPU selector is too long (maximum 511 UTF-8 bytes).");
    goto failed;
  }
  /* setenv may invalidate the inherited selector's storage. */
  char selector_copy[512];
  snprintf(selector_copy, sizeof(selector_copy), "%s", selector);
  selector = selector_copy;
  if (textures < 0 || textures > 4096 || materials < 1 || materials > UINT8_MAX) {
    fail(r, "Invalid model resource count.");
    goto failed;
  }
  r->texture_count = textures;
  r->material_count = materials;
  r->textures = calloc((size_t)textures + 1, sizeof(Texture));
  r->materials = calloc(materials, sizeof(Material));
  if (!r->textures || !r->materials) {
    fail(r, "Model allocation failed.");
    goto failed;
  }
#ifdef __linux__
  // Select through the installed WSL runtime before Mesa initializes GL.
  if (getenv("WSL_DISTRO_NAME")) {
    setenv("EGL_PLATFORM", "surfaceless", 0);
    setenv("GALLIUM_DRIVER", "d3d12", 0);
    int found = avatar_wsl_choose_gpu(selector, wsl_name, sizeof(wsl_name),
                                      &wsl_discrete);
    const char *mesa_name = found ? wsl_name :
      (!gpu_keyword(selector, "auto") && !gpu_keyword(selector, "discrete") ? selector : NULL);
    int env_result = mesa_name
      ? setenv("MESA_D3D12_DEFAULT_ADAPTER_NAME", mesa_name, 1)
      : unsetenv("MESA_D3D12_DEFAULT_ADAPTER_NAME");
    if (env_result) {
      fail(r, "Could not configure the process-local WSL GPU selection.");
      goto failed;
    }
  }
#endif
  WGPUInstanceExtras extras = {.chain.sType =
                                   (WGPUSType)WGPUSType_InstanceExtras};
  const char *backend = getenv("GALATEA_GPU_BACKEND");
  if (backend && strcmp(backend, "auto")) {
    if (!strcmp(backend, "vulkan"))
      extras.backends = WGPUInstanceBackend_Vulkan;
    else if (!strcmp(backend, "gl"))
      extras.backends = WGPUInstanceBackend_GL;
    else if (!strcmp(backend, "dx12"))
      extras.backends = WGPUInstanceBackend_DX12;
    else if (!strcmp(backend, "metal"))
      extras.backends = WGPUInstanceBackend_Metal;
    else {
      fail(r, "GALATEA_GPU_BACKEND must be auto, vulkan, gl, dx12, or metal.");
      goto failed;
    }
  }
  WGPUInstanceDescriptor instance = WGPU_INSTANCE_DESCRIPTOR_INIT;
  instance.nextInChain = &extras.chain;
  r->instance = wgpuCreateInstance(&instance);
  size_t count = wgpuInstanceEnumerateAdapters(r->instance, NULL, NULL);
  WGPUAdapter *adapters = calloc(count ? count : 1, sizeof(WGPUAdapter));
  if (!adapters) {
    fail(r, "Adapter allocation failed.");
    goto failed;
  }
  wgpuInstanceEnumerateAdapters(r->instance, NULL, adapters);
  int best = -1;
  char available[2048] = "";
  for (size_t i = 0; i < count; i++) {
    WGPUAdapterInfo info = WGPU_ADAPTER_INFO_INIT;
    wgpuAdapterGetInfo(adapters[i], &info);
    WGPULimits limits = WGPU_LIMITS_INIT;
    wgpuAdapterGetLimits(adapters[i], &limits);
    int is_gl = info.backendType == WGPUBackendType_OpenGL ||
                info.backendType == WGPUBackendType_OpenGLES;
    int is_discrete = info.adapterType == WGPUAdapterType_DiscreteGPU;
    if (is_gl && wsl_name[0] &&
        gpu_name_contains(info.device.data, info.device.length, wsl_name))
      is_discrete = wsl_discrete;
    int score = info.adapterType == WGPUAdapterType_CPU ? -1
                : is_discrete ? 30 : 20;
    if (info.backendType != WGPUBackendType_OpenGL &&
        info.backendType != WGPUBackendType_OpenGLES)
      score += score < 0 ? 0 : 5;
    if (limits.maxComputeInvocationsPerWorkgroup < 128 || limits.maxComputeWorkgroupSizeX < 128 ||
        limits.maxComputeWorkgroupStorageSize < 12288 ||
        limits.maxStorageBuffersPerShaderStage < 4 ||
        limits.maxColorAttachmentBytesPerSample < 16)
      score = -1;
    size_t used = strlen(available);
    if (used < sizeof(available) - 1)
      snprintf(available + used, sizeof(available) - used, "%s%.*s",
               used ? "; " : "", (int)info.device.length, info.device.data);
    if (gpu_keyword(selector, "discrete") ? !is_discrete :
        (!gpu_keyword(selector, "auto") &&
         !gpu_name_contains(info.device.data, info.device.length, selector)))
      score = -1;
    if (score > best) {
      best = score;
      r->is_gl = is_gl;
      DROP(Adapter, r->adapter);
      r->adapter = adapters[i];
      adapters[i] = NULL;
      snprintf(r->description, sizeof(r->description), "wgpu %s | %.*s",
               info.backendType == WGPUBackendType_Vulkan  ? "Vulkan"
               : info.backendType == WGPUBackendType_D3D12 ? "D3D12"
               : info.backendType == WGPUBackendType_Metal ? "Metal"
                                                           : "GL",
               (int)info.device.length, info.device.data);
    }
    wgpuAdapterInfoFreeMembers(info);
    DROP(Adapter, adapters[i]);
  }
  free(adapters);
  if (!r->adapter) {
    char message[3072];
    snprintf(message, sizeof(message),
      "No compatible hardware GPU matches '%s'. Visible adapters: %s. "
      "Check the GPU name and GALATEA_GPU_BACKEND; CPU fallback is disabled.",
      selector, available[0] ? available : "none");
    fail(r, message);
    goto failed;
  }
  WGPULimits required = WGPU_LIMITS_INIT;
  required.maxColorAttachmentBytesPerSample = 16;
  required.maxStorageBuffersPerShaderStage = 4;
  // Four storage buffers: glyphs, output cells, anchored samples, and resolved source.
  WGPUDeviceDescriptor device = WGPU_DEVICE_DESCRIPTOR_INIT;
  device.requiredLimits = &required;
  device.uncapturedErrorCallbackInfo = (WGPUUncapturedErrorCallbackInfo){
      .callback = device_error, .userdata1 = (void *)r->lifecycle.token};
  device.deviceLostCallbackInfo =
      (WGPUDeviceLostCallbackInfo){.mode = WGPUCallbackMode_AllowSpontaneous,
                                   .callback = device_lost,
                                   .userdata1 = (void *)r->lifecycle.token};
  wgpuAdapterRequestDevice(
      r->adapter, &device,
      (WGPURequestDeviceCallbackInfo){.mode = WGPUCallbackMode_AllowProcessEvents,
                                      .callback = device_requested,
                                      .userdata1 = (void *)r->lifecycle.token});
  /* The pinned implementation completes synchronously. Keep the completion
   * contract explicit for implementations that dispatch through ProcessEvents. */
  double creation_deadline = monotonic_seconds() + 10.;
  while (atomic_load(&r->lifecycle.phase) == DEVICE_CREATING) {
    wgpuInstanceProcessEvents(r->instance);
    if (monotonic_seconds() >= creation_deadline) {
      fail(r, "GPU device creation timed out.");
      break;
    }
    yield_readback();
  }
  if (atomic_load(&r->lifecycle.phase) != DEVICE_READY) goto failed;
  r->device = r->lifecycle.requested_device;
  r->lifecycle.requested_device = NULL;
  r->limits = (WGPULimits)WGPU_LIMITS_INIT;
  wgpuDeviceGetLimits(r->device, &r->limits);
  r->queue = wgpuDeviceGetQueue(r->device);
  WGPUShaderModule module = shader(r, directory, "scene.wgsl");
  if (!module || atomic_load(&r->lifecycle.failed)) {
    DROP(ShaderModule, module);
    goto failed;
  }
  r->scene_layout = scene_layout(r, 1);
  r->shadow_layout = scene_layout(r, 0);
  r->scene = pipeline(r, module, 0, 2.5f);
  r->translucent = pipeline(r, module, 2, 2.5f);
  r->transparent_pick = pipeline(r, module, 3, 2.5f);
  r->shadow_shader = module;
  if (atomic_load(&r->lifecycle.failed))
    goto failed;
  size_t glyph_size;
  unsigned char *glyphs = file_data(r, directory, "glyphs.bin", &glyph_size);
  if (!glyphs)
    goto failed;
  uint32_t *geometry = glyph_atlas_decode(glyphs, glyph_size, &r->glyph_bytes);
  free(glyphs);
  if (!geometry) {
    fail(r, "Invalid or unsupported avatar glyph atlas.");
    goto failed;
  }
  if (r->glyph_bytes > r->limits.maxStorageBufferBindingSize || r->glyph_bytes > r->limits.maxBufferSize) {
    free(geometry);
    fail(r, "Avatar glyph atlas exceeds GPU buffer limits.");
    goto failed;
  }
  r->glyphs = buffer(r, r->glyph_bytes,
                     WGPUBufferUsage_Storage | WGPUBufferUsage_CopyDst, geometry);
  free(geometry);
  module = shader(r, directory, "adaptive.wgsl");
  if (!module || atomic_load(&r->lifecycle.failed)) {
    DROP(ShaderModule, module);
    goto failed;
  }
  WGPUComputePipelineDescriptor compute = WGPU_COMPUTE_PIPELINE_DESCRIPTOR_INIT;
  r->adaptive_layout = adaptive_layout(r);
  compute.layout = r->adaptive_layout;
  compute.compute.module = module;
  compute.compute.entryPoint = S("main");
  r->adaptive = wgpuDeviceCreateComputePipeline(r->device, &compute);
  DROP(ShaderModule, module);
  if (atomic_load(&r->lifecycle.failed)) goto failed;
  module = shader(r, directory, "resolve.wgsl");
  if (!module || atomic_load(&r->lifecycle.failed)) { DROP(ShaderModule,module); goto failed; }
  compute.compute.module=module;
  r->resolve=wgpuDeviceCreateComputePipeline(r->device,&compute);
  DROP(ShaderModule,module);
  module = shader(r, directory, "skinning.wgsl");
  if (!module || atomic_load(&r->lifecycle.failed)) { DROP(ShaderModule,module); goto failed; }
  compute.layout = NULL;
  compute.compute.module = module;
  r->skinning = wgpuDeviceCreateComputePipeline(r->device, &compute);
  DROP(ShaderModule,module);
  if (atomic_load(&r->lifecycle.failed)) goto failed;
  r->uniform =
      buffer(r, 144, WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, NULL);
  r->options =
      buffer(r, 16, WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, NULL);
  WGPUBindGroupEntry entry = WGPU_BIND_GROUP_ENTRY_INIT;
  entry.binding = 0;
  entry.buffer = r->uniform;
  entry.size = 144;
  WGPUBindGroupLayout layout =
      wgpuRenderPipelineGetBindGroupLayout(r->scene, 0);
  r->scene_group = bind(r, layout, &entry, 1);
  DROP(BindGroupLayout, layout);
  if(!prepare_shadow(r,ShadowOff)) goto failed;
  WGPUSamplerDescriptor comparison = WGPU_SAMPLER_DESCRIPTOR_INIT;
  comparison.magFilter = comparison.minFilter = WGPUFilterMode_Linear;
  comparison.compare = WGPUCompareFunction_LessEqual;
  r->shadow_sampler = wgpuDeviceCreateSampler(r->device, &comparison);
  r->environment=texture(r,1,1,1,WGPUTextureFormat_RGBA16Float,WGPUTextureUsage_TextureBinding);
  r->environment_brdf=texture(r,1,1,1,WGPUTextureFormat_RGBA16Float,WGPUTextureUsage_TextureBinding);
  WGPUSamplerDescriptor environment_sampler=WGPU_SAMPLER_DESCRIPTOR_INIT;
  environment_sampler.addressModeU=WGPUAddressMode_Repeat;
  environment_sampler.minFilter=environment_sampler.magFilter=WGPUFilterMode_Linear;
  environment_sampler.mipmapFilter=WGPUMipmapFilterMode_Linear;
  r->environment_sampler=wgpuDeviceCreateSampler(r->device,&environment_sampler);
  bind_lighting(r);
  WGPUSamplerDescriptor sampler = WGPU_SAMPLER_DESCRIPTOR_INIT;
  sampler.magFilter = WGPUFilterMode_Linear;
  sampler.minFilter = WGPUFilterMode_Linear;
  sampler.mipmapFilter = WGPUMipmapFilterMode_Linear;
  sampler.maxAnisotropy = 8;
  r->anisotropy = 8;
  r->sampler = wgpuDeviceCreateSampler(r->device, &sampler);
  unsigned char white[4] = {255, 255, 255, 255};
  if (!avatar_gpu_texture(r, textures, 1, 1, white))
    goto failed;
  if (atomic_load(&r->lifecycle.failed))
    goto failed;
  return r;
failed:
  snprintf(error, capacity, "%s", r->lifecycle.error);
  avatar_gpu_destroy(r);
  return NULL;
}
API const char *avatar_gpu_description(Renderer *r) { return r->description; }
API const char *avatar_gpu_error(Renderer *r) { return r->lifecycle.error; }
API float avatar_gpu_anisotropy(Renderer *r) { return r->anisotropy; }
API void avatar_gpu_reset(Renderer *r) { r->history = 0; }
API int avatar_gpu_mesh(Renderer *r, int vertices, const int *indices,
                        int count) {
  if (vertices < 3 || count < 3 || count % 3)
    return fail(r, "Invalid mesh dimensions.");
  for (int i = 0; i < count; i++)
    if (indices[i] < 0 || indices[i] >= vertices)
      return fail(r, "Mesh index out of bounds.");
  DROP(BindGroup, r->skinning_group);
  DROP(Buffer, r->rest_vertices);
  DROP(Buffer, r->morphs);
  DROP(Buffer, r->pose);
  r->pose_ready = 0;
  DROP(Buffer, r->vertices);
  DROP(Buffer, r->indices);
  r->vertex_count = vertices;
  r->index_count = count;
  r->vertices = buffer(r, (size_t)vertices * 32,
                       WGPUBufferUsage_Vertex | WGPUBufferUsage_Storage, NULL);
  r->indices = buffer(r, (size_t)count * 4,
                      WGPUBufferUsage_Index | WGPUBufferUsage_CopyDst, indices);
  return !atomic_load(&r->lifecycle.failed);
}
/* Upload immutable skinning inputs once. Morph entries are CSR lists per vertex.
   Four storage bindings keep this path within the existing GL device contract. */
API int avatar_gpu_skinning_v2(Renderer *r, const uint32_t *rest, int vertex_count,
                           const uint32_t *morphs, int entries, int bones, int morph_count) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!rest || !morphs || vertex_count != r->vertex_count || bones < 1 || bones > 1000000 ||
      morph_count < 0 || morph_count > 10000 || entries < 0)
    return fail(r,"Invalid skinning input counts.");
  size_t rest_size=(size_t)vertex_count*128, morph_size=(size_t)(entries ? entries : 1)*16;
  size_t pose_size=((size_t)bones*20+4+morph_count)*4;
  if (rest_size>r->limits.maxStorageBufferBindingSize || morph_size>r->limits.maxStorageBufferBindingSize ||
      pose_size>r->limits.maxStorageBufferBindingSize ||
      (uint64_t)((vertex_count+63)/64)>r->limits.maxComputeWorkgroupsPerDimension)
    return fail(r,"Skinning buffers exceed device limits.");
  for (int i=0;i<vertex_count;i++) {
    const uint32_t *v=rest+(size_t)i*32;
    if ((uint64_t)v[16]+v[17]>(uint64_t)entries) return fail(r,"Invalid per-vertex Morph range.");
    for(int j=0;j<4;j++) if(v[8+j]>=(uint32_t)bones) return fail(r,"Invalid skinning bone index.");
    for(int j=0;j<32;j++) if(j<8 || (j>=12 && j<16) || j>=18) {
      float value;memcpy(&value,v+j,4);
      if(!isfinite(value)) return fail(r,"Non-finite skinning vertex input.");
    }
    float sdef;memcpy(&sdef,v+23,4);
    if(sdef!=0.f && sdef!=1.f) return fail(r,"Invalid SDEF flag.");
    if(sdef!=0.f) {
      float weights[4];memcpy(weights,v+12,sizeof(weights));
      if(weights[0]<0.f || weights[0]>1.f || weights[1]<0.f || weights[1]>1.f ||
         fabsf(weights[0]+weights[1]-1.f)>0.00001f || weights[2]!=0.f || weights[3]!=0.f)
        return fail(r,"Invalid SDEF weights.");
    }
  }
  for(int i=0;i<entries;i++) {
    if(morphs[(size_t)i*4+3]>=(uint32_t)morph_count) return fail(r,"Invalid Morph index.");
    for(int j=0;j<3;j++) {float v;memcpy(&v,morphs+(size_t)i*4+j,4);
      if(!isfinite(v)) return fail(r,"Non-finite Morph delta.");}
  }
  DROP(BindGroup,r->skinning_group);DROP(Buffer,r->rest_vertices);DROP(Buffer,r->morphs);DROP(Buffer,r->pose);
  r->rest_vertices=buffer(r,rest_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,rest);
  r->morphs=buffer(r,morph_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,morphs);
  r->pose=buffer(r,pose_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,NULL);
  WGPUBindGroupEntry bindings[4];
  WGPUBuffer buffers[4]={r->rest_vertices,r->morphs,r->pose,r->vertices};
  size_t sizes[4]={rest_size,morph_size,pose_size,(size_t)vertex_count*32};
  for(int i=0;i<4;i++) {bindings[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
    bindings[i].binding=i;bindings[i].buffer=buffers[i];bindings[i].size=sizes[i];}
  WGPUBindGroupLayout layout=wgpuComputePipelineGetBindGroupLayout(r->skinning,0);
  WGPUBindGroupDescriptor desc=WGPU_BIND_GROUP_DESCRIPTOR_INIT;
  desc.layout=layout;desc.entryCount=4;desc.entries=bindings;
  r->skinning_group=wgpuDeviceCreateBindGroup(r->device,&desc);DROP(BindGroupLayout,layout);
  r->bone_count=bones;r->pose_count=(int)(pose_size/4);r->pose_ready=0;
  return !atomic_load(&r->lifecycle.failed);
}
API int avatar_gpu_pose(Renderer *r,const float *pose,int count) {
  if(atomic_load(&r->lifecycle.failed)) return 0;
  if(!r->skinning_group || !pose || count!=r->pose_count || pose[0]!=(float)r->bone_count)
    return fail(r,"Pose layout does not match skinning inputs.");
  for(int i=0;i<count;i++) if(!isfinite(pose[i])) return fail(r,"Non-finite pose input.");
  wgpuQueueWriteBuffer(r->queue,r->pose,0,pose,(size_t)count*4);
  r->pose_ready=1;
  return !atomic_load(&r->lifecycle.failed);
}

static float srgb_decode(float x) {
  return x <= 0.04045f ? x/12.92f : powf((x+0.055f)/1.055f,2.4f);
}
static float srgb_encode(float x) {
  x = fmaxf(0, fminf(1, x));
  return x <= 0.0031308f ? x*12.92f : 1.055f*powf(x,1/2.4f)-0.055f;
}
API int avatar_gpu_texture(Renderer *r, int index, int width, int height,
                           const unsigned char *rgba) {
  if (index < 0 || index > r->texture_count || width < 1 || height < 1 ||
      width > (int)r->limits.maxTextureDimension2D ||
      height > (int)r->limits.maxTextureDimension2D)
    return fail(r, "Invalid texture size or index.");
  int levels = 1;
  for (int n = width > height ? width : height; n > 1; n /= 2) levels++;
  free_texture(&r->textures[index]);
  r->textures[index] = texture(r, width, height, levels, WGPUTextureFormat_RGBA8UnormSrgb,
              WGPUTextureUsage_TextureBinding | WGPUTextureUsage_CopyDst);
  r->textures[index].alpha_min=1.f;
  r->textures[index].alpha_max=0.f;
  size_t bytes = (size_t)width * height * 4;
  unsigned char *encoded = malloc(bytes);
  float *linear = malloc(bytes * sizeof(float));
  if (!encoded || !linear) {
    free(encoded); free(linear);
    return fail(r, "Texture staging allocation failed.");
  }
  float decode[256];
  for (int i=0;i<256;i++) decode[i]=srgb_decode(i/255.f);
  for (size_t i=0;i<bytes;i+=4) {
    float alpha=rgba[i+3]/255.f;
    for (int c=0;c<3;c++) linear[i+c]=decode[rgba[i+c]]*alpha;
    linear[i+3]=alpha;
  }
  for (int level=0;level<levels;level++) {
    // Premultiply and downsample in linear light, then encode for sRGB storage.
    for (size_t i=0;i<(size_t)width*height*4;i+=4) {
      for (int c=0;c<3;c++) encoded[i+c]=(unsigned char)(srgb_encode(linear[i+c])*255+0.5f);
      encoded[i+3]=(unsigned char)(linear[i+3]*255+0.5f);
      float alpha=encoded[i+3]/255.f;
      r->textures[index].alpha_min=fminf(r->textures[index].alpha_min,alpha);
      r->textures[index].alpha_max=fmaxf(r->textures[index].alpha_max,alpha);
    }
    WGPUTexelCopyTextureInfo dest = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
    dest.texture=r->textures[index].texture; dest.mipLevel=level;
    WGPUTexelCopyBufferLayout layout = WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
    layout.bytesPerRow=width*4; layout.rowsPerImage=height;
    WGPUExtent3D extent={(uint32_t)width,(uint32_t)height,1};
    wgpuQueueWriteTexture(r->queue,&dest,encoded,(size_t)width*height*4,&layout,&extent);
    int nw=width>1?width/2:1, nh=height>1?height/2:1;
    if (level+1<levels)
      for (int y=0;y<nh;y++) for (int x=0;x<nw;x++) for(int c=0;c<4;c++) {
        float sum=0; int n=0;
        for(int sy=y*height/nh;sy<(y+1)*height/nh;sy++)
          for(int sx=x*width/nw;sx<(x+1)*width/nw;sx++) {
            sum+=linear[(sy*width+sx)*4+c]; n++;
          }
        linear[(y*nw+x)*4+c]=sum/n;
      }
    width=nw; height=nh;
  }
  free(encoded); free(linear);
  return !atomic_load(&r->lifecycle.failed);
}
static void bind_material(Renderer *r, Material *m) {
  WGPUBindGroupEntry entries[6];
  for (int i=0;i<6;i++) {
    entries[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
    entries[i].binding=i;
  }
  entries[0].textureView=r->textures[m->texture<0?r->texture_count:m->texture].view;
  entries[1].sampler=r->sampler;
  entries[2].buffer=m->buffer;
  entries[2].size=sizeof(m->data);
  entries[3].textureView=r->textures[m->sphere<0?r->texture_count:m->sphere].view;
  entries[4].textureView=r->textures[m->toon<0?r->texture_count:m->toon].view;
  entries[5].textureView=m->roughness.view?m->roughness.view:r->textures[r->texture_count].view;
  DROP(BindGroup,m->group);
  WGPUBindGroupLayout layout=wgpuRenderPipelineGetBindGroupLayout(r->scene,1);
  m->group=bind(r,layout,entries,6);
  DROP(BindGroupLayout,layout);
}
API int avatar_gpu_material(Renderer *r, int index, int first, int count,
                            int tex, const float *diffuse) {
  if (index < 0 || index >= r->material_count || first < 0 || count < 0 ||
      first > r->index_count - count || tex < -1 || tex >= r->texture_count)
    return fail(r, "Invalid material range.");
  Material *m = &r->materials[index];
  m->first = first;
  m->count = count;
  m->texture = tex;
  m->sphere = m->toon = -1;
  free_texture(&m->roughness);
  memcpy(m->diffuse, diffuse, 16);
  float data[52] = {srgb_decode(diffuse[0]), srgb_decode(diffuse[1]), srgb_decode(diffuse[2]), diffuse[3],
                    (float)index,0,0,0, 0,0,0,0, 1,0,0,0};
  memcpy(m->data, data, sizeof(data));
  DROP(BindGroup, m->group);
  DROP(Buffer, m->buffer);
  m->buffer =
      buffer(r, sizeof(m->data), WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, data);
  bind_material(r,m);
  return !atomic_load(&r->lifecycle.failed);
}
/* Linear perceptual roughness in the red channel. No sRGB or alpha processing.
   A 0x0 NULL upload removes the optional map. Other malformed inputs are errors. */
API int avatar_gpu_roughness(Renderer *r,int index,int width,int height,const unsigned char *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if(index<0 || index>=r->material_count || !r->materials[index].buffer)
    return fail(r,"Invalid roughness material index.");
  Material *m=&r->materials[index];
  if(width==0 && height==0 && !values) {
    free_texture(&m->roughness);m->data[27]=0;
    wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
    bind_material(r,m);r->history=0;return !atomic_load(&r->lifecycle.failed);
  }
  if(!values || width<1 || height<1 || width>4096 || height>4096 ||
     width>(int)r->limits.maxTextureDimension2D || height>(int)r->limits.maxTextureDimension2D)
    return fail(r,"Invalid roughness map size or data.");
  size_t count=(size_t)width*height;
  unsigned char *encoded=malloc(count);float *alpha=malloc(count*sizeof(float));
  uint32_t *weights=malloc(count*sizeof(uint32_t));
  if(!encoded || !alpha || !weights) { free(encoded);free(alpha);free(weights);return fail(r,"Roughness staging allocation failed."); }
  for(size_t i=0;i<count;i++) { float v=values[i]/255.f;alpha[i]=v*v;weights[i]=1; }
  int levels=1;for(int n=width>height?width:height;n>1;n/=2) levels++;
  Texture uploaded=texture(r,width,height,levels,WGPUTextureFormat_R8Unorm,WGPUTextureUsage_TextureBinding|WGPUTextureUsage_CopyDst);
  for(int level=0;level<levels && !atomic_load(&r->lifecycle.failed);level++) {
    for(size_t i=0;i<(size_t)width*height;i++) encoded[i]=(unsigned char)(sqrtf(alpha[i])*255.f+.5f);
    WGPUTexelCopyTextureInfo dest=WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
    dest.texture=uploaded.texture;dest.mipLevel=level;
    WGPUTexelCopyBufferLayout layout=WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
    layout.bytesPerRow=width;layout.rowsPerImage=height;
    WGPUExtent3D extent={(uint32_t)width,(uint32_t)height,1};
    wgpuQueueWriteTexture(r->queue,&dest,encoded,(size_t)width*height,&layout,&extent);
    int nw=width>1?width/2:1,nh=height>1?height/2:1;
    if(level+1<levels) for(int y=0;y<nh;y++) for(int x=0;x<nw;x++) {
      float sum=0;uint32_t n=0;
      for(int sy=y*height/nh;sy<(y+1)*height/nh;sy++) for(int sx=x*width/nw;sx<(x+1)*width/nw;sx++) {
        size_t source=(size_t)sy*width+sx;sum+=alpha[source]*weights[source];n+=weights[source];
      }
      alpha[y*nw+x]=sum/n;weights[y*nw+x]=n;
    }
    width=nw;height=nh;
  }
  free(encoded);free(alpha);free(weights);
  if(atomic_load(&r->lifecycle.failed)) { free_texture(&uploaded);return 0; }
  free_texture(&m->roughness);m->roughness=uploaded;m->data[27]=1;
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  bind_material(r,m);r->history=0;return !atomic_load(&r->lifecycle.failed);
}
// Studio override: perceptual roughness, metalness, dielectric F0, diffuse wrap,
// reserved zero (formerly environment strength), authored-shading blend, enabled, reserved zero.
API int avatar_gpu_pbr(Renderer *r, int index, const float *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (index<0 || index>=r->material_count || !r->materials[index].buffer)
    return fail(r,"Invalid studio material index.");
  for(int i=0;i<8;i++)
    if(!isfinite(values[i]) || values[i]<0 || values[i]>(i==4?4.f:1.f))
      return fail(r,"Studio material values are outside their supported range.");
  if(values[0]<.08f || values[6]!=1.f || values[7]!=0.f)
    return fail(r,"Studio material requires roughness >= 0.08, enabled one, and reserved zero.");
  if(values[4]!=0.f)
    return fail(r,"Environment reflection assets were removed; environment strength must be zero.");
  Material *m=&r->materials[index];
  memcpy(m->data+28,values,8*sizeof(float));
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  r->history=0;
  return !atomic_load(&r->lifecycle.failed);
}
/* Optional optical layers: anisotropy, UV rotation radians, clear coat,
   coat roughness, paint sRGB, and paint weight. Zero weight retains texture RGB. */
API int avatar_gpu_layers(Renderer *r, int index, const float *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (index<0 || index>=r->material_count || !r->materials[index].buffer)
    return fail(r,"Invalid optical-layer material index.");
  for(int i=0;i<8;i++)
    if(!isfinite(values[i])) return fail(r,"Optical-layer values must be finite.");
  if(values[0]<0 || values[0]>.9f || fabsf(values[1])>6.283186f ||
     values[2]<0 || values[2]>1 || values[3]<.08f || values[3]>1 ||
     values[4]<0 || values[4]>1 || values[5]<0 || values[5]>1 ||
     values[6]<0 || values[6]>1 || values[7]<0 || values[7]>1)
    return fail(r,"Invalid anisotropy, coat, or paint settings.");
  Material *m=&r->materials[index];memcpy(m->data+36,values,8*sizeof(float));
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  r->history=0;return !atomic_load(&r->lifecycle.failed);
}
/* Optional diffuse band: shade tint sRGB, weight, shift, half-width, two reserved zeros. */
API int avatar_gpu_toon(Renderer *r, int index, const float *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!values || index<0 || index>=r->material_count || !r->materials[index].buffer)
    return fail(r,"Invalid Toon material index or data.");
  for(int i=0;i<8;i++)
    if(!isfinite(values[i]) || values[i]>1.f || values[i]<(i==4?-1.f:0.f))
      return fail(r,"Invalid Toon shade color, weight, shift, or softness.");
  if(values[6]!=0.f || values[7]!=0.f)
    return fail(r,"Toon reserved values must be zero.");
  Material *m=&r->materials[index];memcpy(m->data+44,values,8*sizeof(float));
  for(int i=0;i<3;i++) m->data[44+i]=srgb_decode(values[i]);
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  r->history=0;return !atomic_load(&r->lifecycle.failed);
}
// values: specular RGB, exponent, ambient RGB. Authored colors use sRGB.
API int avatar_gpu_pmx(Renderer *r, int index, int sphere, int mode, int toon, const float *values) {
  if (index<0 || index>=r->material_count || !r->materials[index].buffer ||
      sphere< -1 || sphere>=r->texture_count || toon< -1 || toon>=r->texture_count || mode<0 || mode>2)
    return fail(r,"Invalid PMX material or texture reference.");
  for (int i=0;i<7;i++)
    if (!isfinite(values[i]) || values[i]<0 || (i!=3 && values[i]>1))
      return fail(r,"Invalid PMX color or specular exponent.");
  Material *m=&r->materials[index];
  for (int i=0;i<3;i++) {
    m->data[16+i]=srgb_decode(values[i]);
    m->data[20+i]=srgb_decode(values[4+i]);
  }
  m->data[19]=values[3];
  m->data[24]=1;
  m->data[25]=sphere<0?0:(float)mode;
  m->data[26]=toon>=0?1:0;
  m->sphere=sphere; m->toon=toon;
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  bind_material(r,m);
  return !atomic_load(&r->lifecycle.failed);
}
// Double-sided flag, three reserved zeros, outline strength and RGB.
API int avatar_gpu_surface(Renderer *r, int index, const float *surface) {
  if (index < 0 || index >= r->material_count || !r->materials[index].buffer)
    return fail(r, "Invalid surface material index.");
  for (int i=0;i<8;i++)
    if (!isfinite(surface[i]) || surface[i]<0 || surface[i]>1.f ||
        (i==0 && surface[i]!=0.f && surface[i]!=1.f) || (i>0 && i<4 && surface[i]!=0.f))
      return fail(r, "Invalid material surface parameters.");
  Material *m=&r->materials[index];
  memcpy(m->data+8,surface,8*sizeof(float));
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  return !atomic_load(&r->lifecycle.failed);
}

static int resize(Renderer *r, int width, int height, int output_mode) {
  size_t pixels = (size_t)width * height,
         cell_bytes = pixels / 128 * 20,
         bytes = (output_mode == 2 ? 0 : cell_bytes) + (output_mode ? pixels * 8 : 0);
  if (width == r->width && height == r->height && r->staging_size == bytes)
    return 1;
  // 38 bytes of single-sample targets, 88 of MSAA, 12 of compute storage,
  // Packed cells and optional captured samples share one staging allocation.
  // Driver overhead and model assets are separate.
  if (pixels * 138 + cell_bytes + bytes > 512u * 1024u * 1024u)
    return fail(r, "Avatar frame targets exceed the 512 MiB budget.");
  if (width < 8 || height < 16 || width % 8 || height % 16 ||
      width > (int)r->limits.maxTextureDimension2D ||
      height > (int)r->limits.maxTextureDimension2D ||
      pixels * 8 > r->limits.maxStorageBufferBindingSize ||
      bytes > r->limits.maxBufferSize)
    return fail(r, "Frame exceeds GPU limits or is not an 8x16 cell grid.");
  clear_targets(r);
  r->color = texture(r, width, height, 1, WGPUTextureFormat_RGBA16Float,
                     WGPUTextureUsage_RenderAttachment |
                         WGPUTextureUsage_TextureBinding);
  r->accumulation = texture(r,width,height,1,WGPUTextureFormat_RGBA16Float,
                            WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding);
  r->revealage = texture(r,width,height,1,WGPUTextureFormat_R16Float,
                         WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding);
  r->picking = texture(r, width, height, 1, WGPUTextureFormat_RGBA16Uint,
                       WGPUTextureUsage_RenderAttachment |
                           WGPUTextureUsage_TextureBinding);
  r->depth = texture(r, width, height, 1, WGPUTextureFormat_Depth32Float,
                     WGPUTextureUsage_RenderAttachment);
  r->geometry = texture(r,width,height,1,WGPUTextureFormat_RGBA16Float,
                        WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding);
  r->color_msaa = texture_samples(r,width,height,1,WGPUTextureFormat_RGBA16Float,WGPUTextureUsage_RenderAttachment,4);
  r->accumulation_msaa = texture_samples(r,width,height,1,WGPUTextureFormat_RGBA16Float,WGPUTextureUsage_RenderAttachment,4);
  r->revealage_msaa = texture_samples(r,width,height,1,WGPUTextureFormat_R16Float,WGPUTextureUsage_RenderAttachment,4);
  r->depth_msaa = texture_samples(r,width,height,1,WGPUTextureFormat_Depth32Float,WGPUTextureUsage_RenderAttachment,4);
  r->cells = buffer(r, pixels / 128 * 20,
                    WGPUBufferUsage_Storage | WGPUBufferUsage_CopySrc, NULL);
  r->anchors = buffer(r, pixels * 4, WGPUBufferUsage_Storage, NULL);
  r->resolved = buffer(r, pixels * 8, WGPUBufferUsage_Storage | WGPUBufferUsage_CopySrc, NULL);
  r->staging =
      buffer(r, bytes, WGPUBufferUsage_CopyDst | WGPUBufferUsage_MapRead, NULL);
  r->staging_size = bytes;
  r->output_mode = output_mode;
  WGPUBindGroupEntry entries[11];
  for (int i = 0; i < 11; i++) {
    entries[i] = (WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
    entries[i].binding = i < 9 ? i : i + 1;
  }
  entries[0].textureView = r->color.view;
  entries[1].textureView = r->picking.view;
  entries[2].buffer = r->glyphs;
  entries[2].size = r->glyph_bytes;
  entries[3].buffer = r->options;
  entries[3].size = 16;
  entries[4].buffer = r->cells;
  entries[4].size = pixels / 128 * 20;
  entries[5].buffer = r->anchors;
  entries[5].size = pixels * 4;
  entries[6].buffer = r->resolved;
  entries[6].size = pixels * 8;
  entries[7].textureView = r->accumulation.view;
  entries[8].textureView = r->revealage.view;
  entries[9].textureView = r->geometry.view;
  entries[10].buffer = r->uniform;
  entries[10].size = 144;
  WGPUBindGroupLayout layout =
      wgpuComputePipelineGetBindGroupLayout(r->adaptive, 0);
  r->adaptive_group = bind(r, layout, entries, 11);
  DROP(BindGroupLayout, layout);
  r->width = width;
  r->height = height;
  return !atomic_load(&r->lifecycle.failed);
}
/* Explicit studio settings: direction xyz, key/fill/rim/shadow/exposure,
   followed by a fixed world-space shadow center xyz and radius, reflection,
   angular source radius, area-shadow sample count (0, 8, or 16), and reserved zero. NULL restores
   lighting from the model material properties. Invalid settings leave a sticky error. */
API int avatar_gpu_lighting_v2(Renderer *r, const float *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!values) {
    r->studio = 0; r->history = 0;
    if(!prepare_shadow(r,ShadowOff)) return 0;
    bind_lighting(r);return !atomic_load(&r->lifecycle.failed);
  }
  for (int i = 0; i < 16; i++)
    if (!isfinite(values[i]) || fabsf(values[i]) > 100000.f)
      return fail(r, "Studio lighting requires finite bounded values.");
  float length = sqrtf(values[0]*values[0]+values[1]*values[1]+values[2]*values[2]);
  if (length < 0.0001f || values[11] < 0.01f ||
      values[3] < 0 || values[3] > 8 || values[4] < 0 || values[4] > 4 ||
      values[5] < 0 || values[5] > 2 || values[6] < 0 || values[6] > 1 ||
      values[7] <= 0 || values[7] > 8 || values[12]<0 || values[12]>4 ||
      values[13]<0 || values[13]>0.35f ||
      (values[14]!=0.f && values[14]!=8.f && values[14]!=16.f) || values[15]!=0.f)
    return fail(r, "Invalid studio direction, intensity, shadow amount, exposure, or volume.");
  memcpy(r->lighting, values, sizeof(r->lighting));
  for (int i = 0; i < 3; i++) r->lighting[i] /= length;
  r->studio = 1; r->history = 0;
  ShadowMode mode=values[6]==0.f?ShadowOff:values[13]==0.f?ShadowFiltered:
      values[14]==0.f?ShadowSoft:(ShadowMode)(int)values[14];
  if(!prepare_shadow(r,mode)) return 0;
  bind_lighting(r);
  if(values[12]>0.f && !prepare_environment(r)) return 0;
  return 1;
}

/* Linear filtering stays within the uploaded mip levels' alpha bounds.
 * Keep borderline draws to allow sampler precision differences across backends. */
static int material_visible(Renderer *r, Material *m, float minimum, float maximum) {
  const Texture *t=&r->textures[m->texture<0?r->texture_count:m->texture];
  return m->count>0 && m->diffuse[3]*t->alpha_max>=minimum-0.00001f &&
    m->diffuse[3]*t->alpha_min<=maximum+0.00001f;
}

static int submit(Renderer *r, int width, int height, const float *p, int output_mode) {
  if (r->readback) return fail(r, "A readback is already pending.");
  if (atomic_load(&r->lifecycle.failed) || !resize(r, width, height, output_mode))
    return 0;
  float frame[36] = {p[0],         p[1],
                     p[2],         0,
                     cosf(p[4]),   sinf(p[4]),
                     cosf(p[5]),   sinf(p[5]),
                     p[3],         3.14f * height / (width * p[6]),
                     p[11],        0,
                     (float)width, (float)height,
                     p[6],         p[9],
                     p[7],         p[8],
                     p[10],        0};
  if (r->studio) {
    memcpy(frame+20, r->lighting, 8*sizeof(float));
    memcpy(frame+28, r->lighting+8, 4*sizeof(float));
    frame[32] = 1.f;
    frame[33] = r->lighting[12];
    frame[34] = r->lighting[13];
    frame[35] = r->lighting[13]>0.f?r->lighting[14]:0.f;
  } else {
    frame[20] = -0.4f; frame[21] = 0.7f; frame[22] = -0.6f;
    frame[31] = 1.f;
  }
  uint32_t options[4] = {(uint32_t)width / 8, (uint32_t)height / 16,
                         (uint32_t)!r->history, 0};
  if (!r->skinning_group || !r->pose_ready)
    return fail(r,"A complete pose is required before rendering.");
  wgpuQueueWriteBuffer(r->queue, r->uniform, 0, frame, sizeof(frame));
  wgpuQueueWriteBuffer(r->queue, r->options, 0, options, sizeof(options));
  WGPUCommandEncoder encoder = wgpuDeviceCreateCommandEncoder(r->device, NULL);
  {
    WGPUComputePassEncoder skin=wgpuCommandEncoderBeginComputePass(encoder,NULL);
    wgpuComputePassEncoderSetPipeline(skin,r->skinning);
    wgpuComputePassEncoderSetBindGroup(skin,0,r->skinning_group,0,NULL);
    wgpuComputePassEncoderDispatchWorkgroups(skin,(r->vertex_count+63)/64,1,1);
    wgpuComputePassEncoderEnd(skin);DROP(ComputePassEncoder,skin);
  }
  for(int sample=0;sample<r->shadow_layer_count;sample++) {
    WGPURenderPassDepthStencilAttachment shadow_depth = WGPU_RENDER_PASS_DEPTH_STENCIL_ATTACHMENT_INIT;
    shadow_depth.view = r->shadow_layers[sample];
    shadow_depth.depthLoadOp = WGPULoadOp_Clear;
    shadow_depth.depthStoreOp = WGPUStoreOp_Store;
    shadow_depth.depthClearValue = 1;
    WGPURenderPassDescriptor shadow_pass = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
    shadow_pass.depthStencilAttachment = &shadow_depth;
    // GL cannot sample raw depth and comparison depth from one WGSL depth image.
    WGPURenderPassColorAttachment raw_depth=WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT;
    raw_depth.view=r->shadow_depth_color.view;
    raw_depth.loadOp=WGPULoadOp_Clear;raw_depth.storeOp=WGPUStoreOp_Store;
    raw_depth.clearValue=(WGPUColor){1,1,1,1};
    if(r->shadow_mode==ShadowSoft) {
      shadow_pass.colorAttachmentCount=1;shadow_pass.colorAttachments=&raw_depth;
    }
    WGPURenderPassEncoder shadow_draw = wgpuCommandEncoderBeginRenderPass(encoder, &shadow_pass);
    wgpuRenderPassEncoderSetPipeline(shadow_draw, r->shadow_pipeline);
    wgpuRenderPassEncoderSetBindGroup(shadow_draw, 0, r->scene_group, 0, NULL);
    wgpuRenderPassEncoderSetVertexBuffer(shadow_draw, 0, r->vertices, 0, (size_t)r->vertex_count*32);
    wgpuRenderPassEncoderSetIndexBuffer(shadow_draw, r->indices, WGPUIndexFormat_Uint32, 0, (size_t)r->index_count*4);
    for (int i = 0; i < r->material_count; i++) {
      Material *m = &r->materials[i];
      if (!material_visible(r,m,0.5f,INFINITY)) continue;
      wgpuRenderPassEncoderSetBindGroup(shadow_draw, 1, m->group, 0, NULL);
      wgpuRenderPassEncoderDrawIndexed(shadow_draw, m->count, 1, m->first, 0, sample);
    }
    wgpuRenderPassEncoderEnd(shadow_draw);
    DROP(RenderPassEncoder, shadow_draw);
  }
  WGPURenderPassColorAttachment attachments[2] = {
      WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT, WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT};
  for (int i = 0; i < 2; i++) {
    attachments[i].loadOp = WGPULoadOp_Clear;
    attachments[i].storeOp = WGPUStoreOp_Store;
  }
  attachments[0].view = r->color_msaa.view;
  attachments[0].resolveTarget = r->color.view;
  WGPURenderPassDepthStencilAttachment depth =
      WGPU_RENDER_PASS_DEPTH_STENCIL_ATTACHMENT_INIT;
  depth.view = r->depth_msaa.view;
  depth.depthLoadOp = WGPULoadOp_Clear;
  depth.depthStoreOp = WGPUStoreOp_Store;
  depth.depthClearValue = 1;
  WGPURenderPassDescriptor pass = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
  pass.colorAttachmentCount = 1;
  pass.colorAttachments = attachments;
  pass.depthStencilAttachment = &depth;
  WGPURenderPassEncoder draw =
      wgpuCommandEncoderBeginRenderPass(encoder, &pass);
  wgpuRenderPassEncoderSetPipeline(draw, r->scene);
  wgpuRenderPassEncoderSetBindGroup(draw, 0, r->scene_group, 0, NULL);
  wgpuRenderPassEncoderSetBindGroup(draw, 2, r->shadow_group, 0, NULL);
  wgpuRenderPassEncoderSetVertexBuffer(draw, 0, r->vertices, 0,
                                       (size_t)r->vertex_count * 32);
  wgpuRenderPassEncoderSetIndexBuffer(draw, r->indices, WGPUIndexFormat_Uint32,
                                      0, (size_t)r->index_count * 4);
  for (int i = 0; i < r->material_count; i++) {
    Material *m = &r->materials[i];
    if (!material_visible(r,m,0.995f,INFINITY))
      continue;
    wgpuRenderPassEncoderSetBindGroup(draw, 1, m->group, 0, NULL);
    wgpuRenderPassEncoderDrawIndexed(draw, m->count, 1, m->first, 0, 0);
  }
  wgpuRenderPassEncoderEnd(draw);
  DROP(RenderPassEncoder, draw);
  // MSAA transparency shares opaque coverage/depth. Picking remains single-sample.
  for (int phase=0;phase<2;phase++) {
    pass.colorAttachmentCount=2;
    depth.view=phase==0?r->depth_msaa.view:r->depth.view;
    depth.depthLoadOp=phase==0?WGPULoadOp_Load:WGPULoadOp_Clear;
    depth.depthStoreOp=WGPUStoreOp_Store;
    for (int i=0;i<2;i++) attachments[i].storeOp=WGPUStoreOp_Store;
    attachments[0].view=phase==0?r->accumulation_msaa.view:r->geometry.view;
    attachments[1].view=phase==0?r->revealage_msaa.view:r->picking.view;
    attachments[0].resolveTarget=phase==0?r->accumulation.view:NULL;
    attachments[1].resolveTarget=phase==0?r->revealage.view:NULL;
    attachments[0].loadOp=WGPULoadOp_Clear;
    attachments[1].loadOp=WGPULoadOp_Clear;
    attachments[1].clearValue=phase==0?(WGPUColor){1,1,1,1}:(WGPUColor){0,0,0,0};
    draw=wgpuCommandEncoderBeginRenderPass(encoder,&pass);
    wgpuRenderPassEncoderSetPipeline(draw,phase==0?r->translucent:r->transparent_pick);
    wgpuRenderPassEncoderSetBindGroup(draw,0,r->scene_group,0,NULL);
    wgpuRenderPassEncoderSetBindGroup(draw,2,r->shadow_group,0,NULL);
    wgpuRenderPassEncoderSetVertexBuffer(draw,0,r->vertices,0,(size_t)r->vertex_count*32);
    wgpuRenderPassEncoderSetIndexBuffer(draw,r->indices,WGPUIndexFormat_Uint32,0,(size_t)r->index_count*4);
    for (int i=0;i<r->material_count;i++) {
      Material *m=&r->materials[i];
      if (!material_visible(r,m,phase==0?0.00392f:0.15f,phase==0?0.995f:INFINITY)) continue;
      wgpuRenderPassEncoderSetBindGroup(draw,1,m->group,0,NULL);
      wgpuRenderPassEncoderDrawIndexed(draw,m->count,1,m->first,0,0);
    }
    wgpuRenderPassEncoderEnd(draw);
    DROP(RenderPassEncoder,draw);
  }
  WGPUComputePassEncoder compute =
      wgpuCommandEncoderBeginComputePass(encoder, NULL);
  wgpuComputePassEncoderSetPipeline(compute, r->resolve);
  wgpuComputePassEncoderSetBindGroup(compute, 0, r->adaptive_group, 0, NULL);
  wgpuComputePassEncoderDispatchWorkgroups(compute,width/8,height/8,1);
  if (output_mode != 2) {
    wgpuComputePassEncoderSetPipeline(compute, r->adaptive);
    wgpuComputePassEncoderDispatchWorkgroups(compute, width / 8, height / 16, 1);
  }
  wgpuComputePassEncoderEnd(compute);
  DROP(ComputePassEncoder, compute);
  if (output_mode != 2)
    wgpuCommandEncoderCopyBufferToBuffer(encoder, r->cells, 0, r->staging, 0,
        (size_t)width * height / 128 * 20);
  if (output_mode)
    wgpuCommandEncoderCopyBufferToBuffer(encoder, r->resolved, 0, r->staging,
        output_mode == 2 ? 0 : (size_t)width * height / 128 * 20, (size_t)width * height * 8);
  WGPUCommandBuffer commands = wgpuCommandEncoderFinish(encoder, NULL);
  wgpuQueueSubmit(r->queue, 1, &commands);
  DROP(CommandBuffer, commands);
  DROP(CommandEncoder, encoder);
  if (atomic_load(&r->lifecycle.failed))
    return 0;
  r->readback = map_readback(r, r->staging, r->staging_size);
  return r->readback != NULL && !atomic_load(&r->lifecycle.failed);
}
/* Poll returns 0 pending, 1 ready, or -1 failed. Collection never waits. */
API int avatar_gpu_poll_cells(Renderer *r) {
  if (!r->readback) { fail(r, "No readback is pending."); return -1; }
  return poll_readback(r, r->readback);
}
/* Return to managed cancellation/timeout checks after a one-millisecond slice.
 * Short sleeps avoid imposing a full millisecond on an almost-complete frame.
 * Driver polls remain nonblocking; this wait creates no thread or callback. */
API int avatar_gpu_wait_cells(Renderer *r) {
  double deadline=monotonic_seconds()+0.001;
  unsigned delay_us=50;
  int state;
  while((state=avatar_gpu_poll_cells(r))==0) {
    double remaining=deadline-monotonic_seconds();
    if(remaining<=0.) break;
    unsigned sleep_us=(unsigned)fmin(delay_us,remaining*1e6);
    if(!sleep_us) break;
#ifdef _WIN32
    if(!r->readback_timer) {
      r->readback_timer=CreateWaitableTimerExW(NULL,NULL,CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
        TIMER_MODIFY_STATE|SYNCHRONIZE);
      if(!r->readback_timer)
        r->readback_timer=CreateWaitableTimerExW(NULL,NULL,0,TIMER_MODIFY_STATE|SYNCHRONIZE);
      if(!r->readback_timer) { fail(r,"Cannot create GPU readback timer.");return -1; }
    }
    LARGE_INTEGER due;due.QuadPart=-(LONGLONG)sleep_us*10;
    if(!SetWaitableTimer(r->readback_timer,&due,0,NULL,NULL,FALSE) ||
       WaitForSingleObject(r->readback_timer,1)==WAIT_FAILED) {
      fail(r,"GPU readback timer failed.");return -1;
    }
#else
    struct timespec delay={0,(long)sleep_us*1000};
    nanosleep(&delay,NULL);
#endif
    if(delay_us<400) delay_us*=2;
  }
  return state;
}
static int collect(Renderer *r, uint32_t *out, size_t bytes,
                   uint32_t *samples, size_t sample_bytes) {
  size_t cell_bytes = r->output_mode == 2 ? 0 : (size_t)r->width * r->height / 128 * 20;
  size_t required_samples = r->output_mode ? (size_t)r->width * r->height * 8 : 0;
  if (!r->readback || atomic_load(&r->readback->state) != 1 ||
      atomic_load(&r->lifecycle.failed) || (cell_bytes && (!out || bytes < cell_bytes)) ||
      (required_samples && (!samples || sample_bytes < required_samples)))
    return fail(r, "Readback is not ready or destination is too small.");
  const void *data = wgpuBufferGetConstMappedRange(r->staging, 0, r->staging_size);
  if (!data) return fail(r, "Mapped readback is unavailable.");
  if (out && cell_bytes) memcpy(out, data, cell_bytes);
  if (samples && required_samples)
    memcpy(samples, (const uint8_t *)data + cell_bytes, required_samples);
  wgpuBufferUnmap(r->staging);
  release_readback(r->readback);
  r->readback = NULL;
  r->history = r->output_mode != 2;
  return 1;
}
API int avatar_gpu_collect_cells(Renderer *r, uint32_t *out, size_t bytes) {
  if (r->output_mode != 0) return fail(r, "Cell collection requires a cell submission.");
  return collect(r, out, bytes, NULL, 0);
}
API int avatar_gpu_collect_capture(Renderer *r, uint32_t *out, size_t bytes,
                                   uint32_t *samples, size_t sample_bytes) {
  if (r->output_mode != 1) return fail(r, "No diagnostic capture was submitted.");
  return collect(r, out, bytes, samples, sample_bytes);
}
API int avatar_gpu_submit_cells(Renderer *r, const float *vertices, int columns,
                                int rows, const float *p) {
  if (columns < 1 || rows < 1 || columns > 1024 || rows > 1024)
    return fail(r, "Invalid terminal grid dimensions.");
  // Keep the active C ABI; CPU vertex uploads are no longer supported.
  if (vertices) return fail(r, "CPU vertex uploads are unsupported.");
  return submit(r, columns * 8, rows * 16, p, 0);
}
/* Diagnostic samples are resolved RGB24/material and height pairs, before fitting. */
API int avatar_gpu_submit_capture(Renderer *r, int columns, int rows, const float *p) {
  if (columns < 1 || rows < 1 || columns > 1024 || rows > 1024 ||
      (size_t)columns * rows > 262144)
    return fail(r, "Invalid diagnostic grid dimensions.");
  return submit(r, columns * 8, rows * 16, p, 1);
}
API int avatar_gpu_submit_pixels(Renderer *r, int width, int height, const float *p) {
  if (width < 8 || height < 16 || width > 8192 || height > 8192)
    return fail(r, "Invalid pixel viewport dimensions.");
  return submit(r, width, height, p, 2);
}
API int avatar_gpu_collect_pixels(Renderer *r, uint32_t *samples, size_t bytes) {
  if (r->output_mode != 2) return fail(r, "No pixel frame was submitted.");
  return collect(r, NULL, 0, samples, bytes);
}
