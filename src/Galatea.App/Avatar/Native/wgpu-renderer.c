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
#ifdef __linux__
#include <unistd.h>
#endif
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
  uint32_t columns, rows, reset, mode;
  uint32_t color_mode, backdrop_rgb, foreground_rgb, flags;
} StageUniform;
_Static_assert(sizeof(StageUniform) == 32, "Stage uniform layout");

typedef struct {
  WGPUTexture texture;
  WGPUTextureView view;
  float alpha_min, alpha_max;
} Texture;

typedef struct {
  int first, count, texture, sphere, toon;
  float diffuse[4];
  float alpha_scale, alpha_add;
  float data[68];
  Texture roughness, normal_map, sdf_map;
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

#define VERTEX_STRIDE 48
#define BLOOM_LEVELS 5
/* Supersampled targets stay under this many pixels; larger grids fall back to a lower scale. */
#define QUALITY_PIXELS 2400000u
#define MAX_SCALE 3

typedef enum { ShadowOff, ShadowSoft } ShadowMode;

typedef struct {
  WGPUInstance instance;
  WGPUAdapter adapter;
  WGPUDevice device;
  WGPUQueue queue;
  WGPURenderPipeline scene, scene_opaque_cull, scene_opaque, scene_cutout_cull,
      outline, translucent_back, translucent, brow_bleed,
      transparent_pick, picking_opaque_cull, picking_opaque, picking_cutout_cull,
      shadow_pipeline, shadow_opaque_cull, shadow_opaque, shadow_cutout_cull,
      bloom_pipeline, bloom_up_pipeline;
  WGPUShaderModule shadow_shader;
  WGPUPipelineLayout scene_layout, shadow_layout, bloom_layout;
  WGPUComputePipeline resolve, adaptive, skinning, downsample;
  WGPUBuffer rest_vertices, morphs, pose;
  WGPUBindGroup skinning_group;
  int bone_count, pose_count, pose_ready;
  WGPUPipelineLayout adaptive_layout, resolve_layout;
  WGPUBuffer vertices, indices, uniform, options, glyphs, cells, anchors,
      resolved, resolved_high, graphics, staging, sample_params, graphics_params;
  WGPUBuffer bloom_params[2 * BLOOM_LEVELS];
  WGPUBindGroup scene_group, adaptive_group, resolve_group, graphics_group, shadow_group;
  WGPUBindGroup bloom_groups[2 * BLOOM_LEVELS];
  WGPUSampler sampler, shadow_sampler, environment_sampler, linear_clamp;
  Texture shadow, shadow_depth_color, environment, environment_brdf, flat_normal;
  float lighting[16];
  float post[4];
  ShadowMode shadow_mode;
  int environment_ready;
  char asset_directory[4096];
  Texture *textures;
  Material *materials;
  Texture color, picking, depth, geometry;
  Texture bloom_down[BLOOM_LEVELS], bloom_up[BLOOM_LEVELS];
  Texture color_msaa, depth_msaa;
  /* width/height: 8x16 sample grid; target_*: supersampled render targets; out_*: graphics output. */
  int texture_count, material_count, vertex_count, index_count, width, height,
      target_width, target_height, out_width, out_height, scale, bloom_levels,
      history, output_mode, software_adapter;
  uint32_t mode, color_mode, backdrop_rgb, foreground_rgb;
  WGPULimits limits;
  size_t staging_size, glyph_bytes;
  Readback *readback;
#ifdef _WIN32
  HANDLE readback_timer;
#endif
  float anisotropy;
  unsigned char *tex_encoded;
  size_t tex_encoded_cap;
  float *tex_linear;
  size_t tex_linear_cap;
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

static unsigned char *shader_code(Renderer *r, const char *directory,
                                  const char *name, int stage_visuals, size_t *size) {
  unsigned char *code = file_data(r, directory, name, size);
  if (!code || !stage_visuals) return code;
  size_t prefix_size;
  unsigned char *prefix = file_data(r, directory, "stage-visuals.wgsl", &prefix_size);
  unsigned char *joined = prefix ? realloc(prefix, prefix_size + 1 + *size + 1) : NULL;
  if (joined) {
    joined[prefix_size] = '\n';
    memcpy(joined + prefix_size + 1, code, *size + 1);
    *size += prefix_size + 1;
  } else if (prefix) {
    free(prefix);
    fail(r, "Shader allocation failed.");
  }
  free(code);
  return joined;
}

static WGPUShaderModule shader(Renderer *r, const char *directory,
                               const char *name, int stage_visuals) {
  size_t n;
  unsigned char *p = shader_code(r, directory, name, stage_visuals, &n);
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
  d.mipLevelCount = (uint32_t)levels;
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

static WGPURenderPipeline pipeline_variant(Renderer *, WGPUShaderModule, int, float, WGPUCullMode, int);
static WGPURenderPipeline pipeline(Renderer *, WGPUShaderModule, int, float);

static int shadow_size(const Renderer *r) { return r->software_adapter ? 1024 : 2048; }

/* Disabled shadow bindings use 1x1 placeholders. */
static int prepare_shadow(Renderer *r, ShadowMode mode) {
  if (r->shadow.view && r->shadow_mode == mode) return 1;
  int size = mode == ShadowOff ? 1 : shadow_size(r);
  Texture next = texture(r, size, size, 1, WGPUTextureFormat_Depth32Float,
      WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding);
  Texture raw = texture(r, size, size, 1, WGPUTextureFormat_RGBA8Unorm,
      WGPUTextureUsage_TextureBinding | (mode == ShadowSoft ? WGPUTextureUsage_RenderAttachment : 0));
  WGPURenderPipeline next_pipeline = mode == ShadowOff ? NULL :
      pipeline_variant(r, r->shadow_shader, 5, 2.5f, WGPUCullMode_None, 0);
  WGPURenderPipeline next_cutout_cull = mode == ShadowOff ? NULL :
      pipeline_variant(r, r->shadow_shader, 5, 2.5f, WGPUCullMode_Back, 0);
  WGPURenderPipeline next_opaque = mode == ShadowOff ? NULL :
      pipeline_variant(r, r->shadow_shader, 5, 2.5f, WGPUCullMode_None, 1);
  WGPURenderPipeline next_opaque_cull = mode == ShadowOff ? NULL :
      pipeline_variant(r, r->shadow_shader, 5, 2.5f, WGPUCullMode_Back, 1);
  int complete = next.view && raw.view &&
      (mode == ShadowOff || (next_pipeline && next_cutout_cull && next_opaque && next_opaque_cull));
  if (!complete || atomic_load(&r->lifecycle.failed)) {
    DROP(RenderPipeline, next_pipeline);
    DROP(RenderPipeline, next_cutout_cull);
    DROP(RenderPipeline, next_opaque);
    DROP(RenderPipeline, next_opaque_cull);
    free_texture(&raw);
    free_texture(&next);
    return fail(r, "Shadow resource allocation failed.");
  }
  DROP(BindGroup, r->shadow_group);
  DROP(RenderPipeline, r->shadow_pipeline); r->shadow_pipeline = next_pipeline;
  DROP(RenderPipeline, r->shadow_cutout_cull); r->shadow_cutout_cull = next_cutout_cull;
  DROP(RenderPipeline, r->shadow_opaque); r->shadow_opaque = next_opaque;
  DROP(RenderPipeline, r->shadow_opaque_cull); r->shadow_opaque_cull = next_opaque_cull;
  free_texture(&r->shadow); r->shadow = next;
  free_texture(&r->shadow_depth_color); r->shadow_depth_color = raw;
  r->shadow_mode = mode;
  return 1;
}

static void clear_targets(Renderer *r) {
  DROP(BindGroup, r->adaptive_group);
  DROP(BindGroup, r->resolve_group);
  DROP(BindGroup, r->graphics_group);
  for (int i = 0; i < 2 * BLOOM_LEVELS; i++) DROP(BindGroup, r->bloom_groups[i]);
  free_texture(&r->color);
  free_texture(&r->picking);
  free_texture(&r->depth);
  free_texture(&r->geometry);
  for (int i = 0; i < BLOOM_LEVELS; i++) {
    free_texture(&r->bloom_down[i]);
    free_texture(&r->bloom_up[i]);
  }
  free_texture(&r->color_msaa);
  free_texture(&r->depth_msaa);
  DROP(Buffer, r->cells);
  DROP(Buffer, r->anchors);
  DROP(Buffer, r->resolved);
  DROP(Buffer, r->resolved_high);
  DROP(Buffer, r->graphics);
  DROP(Buffer, r->staging);
  r->width = r->height = r->history = 0;
  r->target_width = r->target_height = r->out_width = r->out_height = 0;
  r->scale = r->bloom_levels = 0;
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
    free_texture(&r->materials[i].normal_map);
    free_texture(&r->materials[i].sdf_map);
  }
  for (int i = 0; r->textures && i <= r->texture_count; i++)
    free_texture(&r->textures[i]);
  free_texture(&r->flat_normal);
  DROP(BindGroup, r->scene_group);
  DROP(BindGroup, r->shadow_group);
  free_texture(&r->shadow);
  free_texture(&r->shadow_depth_color);
  free_texture(&r->environment);
  free_texture(&r->environment_brdf);
  DROP(Sampler, r->shadow_sampler);
  DROP(Sampler, r->environment_sampler);
  DROP(Sampler, r->linear_clamp);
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
  for (int i = 0; i < 2 * BLOOM_LEVELS; i++) DROP(Buffer, r->bloom_params[i]);
  DROP(Buffer, r->sample_params);
  DROP(Buffer, r->graphics_params);
  DROP(RenderPipeline, r->scene);
  DROP(RenderPipeline, r->scene_opaque_cull);
  DROP(RenderPipeline, r->scene_opaque);
  DROP(RenderPipeline, r->scene_cutout_cull);
  DROP(RenderPipeline, r->outline);
  DROP(RenderPipeline, r->translucent_back);
  DROP(RenderPipeline, r->translucent);
  DROP(RenderPipeline, r->brow_bleed);
  DROP(RenderPipeline, r->transparent_pick);
  DROP(RenderPipeline, r->picking_opaque_cull);
  DROP(RenderPipeline, r->picking_opaque);
  DROP(RenderPipeline, r->picking_cutout_cull);
  DROP(RenderPipeline, r->shadow_pipeline);
  DROP(RenderPipeline, r->shadow_opaque_cull);
  DROP(RenderPipeline, r->shadow_opaque);
  DROP(RenderPipeline, r->shadow_cutout_cull);
  DROP(RenderPipeline, r->bloom_pipeline);
  DROP(RenderPipeline, r->bloom_up_pipeline);
  DROP(ShaderModule, r->shadow_shader);
  DROP(PipelineLayout, r->scene_layout);
  DROP(PipelineLayout, r->shadow_layout);
  DROP(PipelineLayout, r->bloom_layout);
  DROP(ComputePipeline, r->skinning);
  DROP(ComputePipeline, r->resolve);
  DROP(ComputePipeline, r->adaptive);
  DROP(ComputePipeline, r->downsample);
  DROP(PipelineLayout, r->adaptive_layout);
  DROP(PipelineLayout, r->resolve_layout);
  DROP(Sampler, r->sampler);
  DROP(Queue, r->queue);
  if (r->device)
    wgpuDeviceDestroy(r->device);
  DROP(Device, r->device);
  DROP(Adapter, r->adapter);
  DROP(Instance, r->instance);
  free(r->tex_encoded);
  free(r->tex_linear);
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
  for(int i=0;i<6;i++) { entries[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;entries[i].binding=(uint32_t)i; }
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
  destination.texture=target->texture;destination.mipLevel=(uint32_t)level;
  WGPUTexelCopyBufferLayout layout=WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
  layout.bytesPerRow=(uint32_t)width*8;layout.rowsPerImage=(uint32_t)height;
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

// mode: 0 opaque MSAA, 1 ordered translucent backfaces MSAA, 2 ordered translucent frontfaces MSAA,
//       3 picking/geometry, 5 packed-depth shadow, 6 inverted-hull MSAA outline,
//       7 occluded brow/eyelash see-through bangs MSAA.
static WGPURenderPipeline pipeline_variant(Renderer *r, WGPUShaderModule module, int mode, float shadow_bias,
                                           WGPUCullMode cull_override, int guaranteed_opaque) {
  WGPURenderPipelineDescriptor d = WGPU_RENDER_PIPELINE_DESCRIPTOR_INIT;
  int is_shadow = mode == 5;
  d.layout = is_shadow ? r->shadow_layout : r->scene_layout;
  d.vertex.module = module;
  d.vertex.entryPoint = S(mode == 6 ? "outline_vertex" : is_shadow ? "shadow_vertex" : "scene_vertex");
  WGPUVertexAttribute attributes[4] = {WGPU_VERTEX_ATTRIBUTE_INIT,
                                       WGPU_VERTEX_ATTRIBUTE_INIT,
                                       WGPU_VERTEX_ATTRIBUTE_INIT,
                                       WGPU_VERTEX_ATTRIBUTE_INIT};
  for (int i = 0; i < 4; i++) {
    attributes[i].format =
        i == 2 ? WGPUVertexFormat_Float32x2 :
        i == 3 ? WGPUVertexFormat_Float32x4 : WGPUVertexFormat_Float32x3;
    attributes[i].offset = (i == 0 ? 0 : i == 1 ? 3 : i == 2 ? 6 : 8) * sizeof(float);
    attributes[i].shaderLocation = (uint32_t)i;
  }
  WGPUVertexBufferLayout vertex = WGPU_VERTEX_BUFFER_LAYOUT_INIT;
  vertex.arrayStride = VERTEX_STRIDE;
  vertex.attributeCount = mode == 6 ? 4 : 3;
  vertex.attributes = attributes;
  d.vertex.bufferCount = 1;
  d.vertex.buffers = &vertex;
  WGPUColorTargetState targets[2] = {WGPU_COLOR_TARGET_STATE_INIT, WGPU_COLOR_TARGET_STATE_INIT};
  targets[0].format = WGPUTextureFormat_RGBA16Float;
  targets[1].format = WGPUTextureFormat_RGBA16Uint;
  WGPUBlendState over = WGPU_BLEND_STATE_INIT;
  if (mode == 1 || mode == 2 || mode == 6 || mode == 7) {
    over.color.srcFactor = WGPUBlendFactor_One;
    over.color.dstFactor = WGPUBlendFactor_OneMinusSrcAlpha;
    over.alpha.srcFactor = WGPUBlendFactor_One;
    over.alpha.dstFactor = WGPUBlendFactor_OneMinusSrcAlpha;
    targets[0].blend = &over;
  }
  if (mode == 3) targets[0].format = WGPUTextureFormat_RGBA16Float;
  if (mode == 5) targets[0].format = WGPUTextureFormat_RGBA8Unorm;
  WGPUFragmentState fs = WGPU_FRAGMENT_STATE_INIT;
  fs.module = module;
  const char *frag_entry =
      mode == 7 ? "brow_bleed_fragment" :
      mode == 6 ? "outline_fragment" :
      (mode == 1 || mode == 2) ? "translucent_fragment" :
      mode == 3 ? (guaranteed_opaque ? "picking_opaque_fragment" : "picking_fragment") :
      mode == 5 ? (guaranteed_opaque ? "shadow_opaque_depth_fragment" : "shadow_depth_fragment") :
      (guaranteed_opaque ? "scene_opaque_fragment" : "scene_fragment");
  fs.entryPoint = S(frag_entry);
  fs.targetCount = mode == 3 ? 2 : 1;
  fs.targets = targets;
  d.fragment = &fs;
  WGPUDepthStencilState depth = WGPU_DEPTH_STENCIL_STATE_INIT;
  depth.format = WGPUTextureFormat_Depth32Float;
  depth.depthWriteEnabled =
      (mode == 1 || mode == 2 || mode == 7) ? WGPUOptionalBool_False : WGPUOptionalBool_True;
  depth.depthCompare =
      mode == 7 ? WGPUCompareFunction_Greater :
      (mode == 1 || mode == 2) ? WGPUCompareFunction_LessEqual : WGPUCompareFunction_Less;
  if (is_shadow) {
    depth.depthBias = 2;
    depth.depthBiasSlopeScale = shadow_bias;
  }
  d.depthStencil = &depth;
  // PMX uses clockwise front faces. Inverted-hull outlines and translucent backfaces cull front faces.
  d.primitive.frontFace = WGPUFrontFace_CW;
  d.primitive.cullMode =
      cull_override != WGPUCullMode_Undefined ? cull_override :
      (mode == 1 || mode == 6) ? WGPUCullMode_Front :
      (mode == 2 || mode == 7) ? WGPUCullMode_Back : WGPUCullMode_None;
  d.multisample.count = (mode >= 3 && mode != 6 && mode != 7) ? 1 : 4;
  return wgpuDeviceCreateRenderPipeline(r->device, &d);
}

static WGPURenderPipeline pipeline(Renderer *r, WGPUShaderModule module, int mode, float shadow_bias) {
  return pipeline_variant(r, module, mode, shadow_bias, WGPUCullMode_Undefined, 0);
}

static WGPUPipelineLayout scene_layout(Renderer *r, int shadows) {
  WGPUBindGroupLayoutEntry frame = WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
  frame.visibility = WGPUShaderStage_Vertex | WGPUShaderStage_Fragment;
  frame.buffer.type = WGPUBufferBindingType_Uniform;
  frame.buffer.minBindingSize = 192;
  WGPUBindGroupLayoutDescriptor desc = WGPU_BIND_GROUP_LAYOUT_DESCRIPTOR_INIT;
  desc.entryCount = 1; desc.entries = &frame;
  WGPUBindGroupLayout groups[3];
  groups[0] = wgpuDeviceCreateBindGroupLayout(r->device, &desc);
  WGPUBindGroupLayoutEntry material[8];
  for (int i = 0; i < 8; i++) {
    material[i] = (WGPUBindGroupLayoutEntry)WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
    material[i].binding = (uint32_t)i;
    material[i].visibility = i == 2 ? (WGPUShaderStage_Vertex | WGPUShaderStage_Fragment) : WGPUShaderStage_Fragment;
  }
  material[0].texture.sampleType = WGPUTextureSampleType_Float;
  material[0].texture.viewDimension = WGPUTextureViewDimension_2D;
  material[1].sampler.type = WGPUSamplerBindingType_Filtering;
  material[2].buffer.type = WGPUBufferBindingType_Uniform;
  material[2].buffer.minBindingSize = 272;
  for (int i = 3; i < 8; i++) {
    material[i].texture.sampleType = WGPUTextureSampleType_Float;
    material[i].texture.viewDimension = WGPUTextureViewDimension_2D;
  }
  desc.entryCount = 8; desc.entries = material;
  groups[1] = wgpuDeviceCreateBindGroupLayout(r->device, &desc);
  if (shadows) {
    WGPUBindGroupLayoutEntry entries[6];
    for (int i=0;i<6;i++) {
      entries[i]=(WGPUBindGroupLayoutEntry)WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
      entries[i].binding=(uint32_t)i;entries[i].visibility=WGPUShaderStage_Fragment;
    }
    entries[0].texture.sampleType = WGPUTextureSampleType_Depth;
    entries[0].texture.viewDimension = WGPUTextureViewDimension_2D;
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

static WGPUPipelineLayout bloom_pipeline_layout(Renderer *r, WGPURenderPipeline *out_down,
                                                WGPURenderPipeline *out_up, WGPUShaderModule module) {
  WGPUBindGroupLayoutEntry entries[4];
  for (int i = 0; i < 4; i++) {
    entries[i] = (WGPUBindGroupLayoutEntry)WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
    entries[i].binding = (uint32_t)i;
    entries[i].visibility = WGPUShaderStage_Fragment;
  }
  entries[0].texture.sampleType = WGPUTextureSampleType_Float;
  entries[0].texture.viewDimension = WGPUTextureViewDimension_2D;
  entries[1].sampler.type = WGPUSamplerBindingType_Filtering;
  entries[2].buffer.type = WGPUBufferBindingType_Uniform;
  entries[2].buffer.minBindingSize = 16;
  entries[3].texture.sampleType = WGPUTextureSampleType_Float;
  entries[3].texture.viewDimension = WGPUTextureViewDimension_2D;
  WGPUBindGroupLayoutDescriptor desc = WGPU_BIND_GROUP_LAYOUT_DESCRIPTOR_INIT;
  desc.entryCount = 4; desc.entries = entries;
  WGPUBindGroupLayout group = wgpuDeviceCreateBindGroupLayout(r->device, &desc);
  WGPUPipelineLayoutDescriptor pl = WGPU_PIPELINE_LAYOUT_DESCRIPTOR_INIT;
  pl.bindGroupLayoutCount = 1; pl.bindGroupLayouts = &group;
  WGPUPipelineLayout layout = wgpuDeviceCreatePipelineLayout(r->device, &pl);
  DROP(BindGroupLayout, group);

  WGPUColorTargetState target = WGPU_COLOR_TARGET_STATE_INIT;
  target.format = WGPUTextureFormat_RGBA16Float;
  WGPUFragmentState fs = WGPU_FRAGMENT_STATE_INIT;
  fs.module = module;
  fs.entryPoint = S("bloom_down");
  fs.targetCount = 1;
  fs.targets = &target;
  WGPURenderPipelineDescriptor d = WGPU_RENDER_PIPELINE_DESCRIPTOR_INIT;
  d.layout = layout;
  d.vertex.module = module;
  d.vertex.entryPoint = S("bloom_vertex");
  d.fragment = &fs;
  d.multisample.count = 1;
  *out_down = wgpuDeviceCreateRenderPipeline(r->device, &d);
  fs.entryPoint = S("bloom_up");
  *out_up = wgpuDeviceCreateRenderPipeline(r->device, &d);
  return layout;
}

/* Compute bindings. Fitting uses glyphs, cells, anchors, and resolved samples; resolve and downsample
 * use the scene targets and both resolved buffers. Separate layouts keep each stage within the
 * four storage buffers that GL backends allow. */
static const uint32_t fit_bindings[] = {2, 3, 4, 5, 6};
static const uint32_t resolve_bindings[] = {0, 1, 3, 6, 7, 8, 10, 11, 12, 13};
#define FIT_BINDINGS (sizeof(fit_bindings) / sizeof(fit_bindings[0]))
#define RESOLVE_BINDINGS (sizeof(resolve_bindings) / sizeof(resolve_bindings[0]))

static WGPUPipelineLayout compute_layout(Renderer *r, const uint32_t *bindings, size_t count) {
  WGPUBindGroupLayoutEntry entries[16];
  for (size_t i = 0; i < count; i++) {
    uint32_t binding = bindings[i];
    entries[i] = (WGPUBindGroupLayoutEntry)WGPU_BIND_GROUP_LAYOUT_ENTRY_INIT;
    entries[i].binding = binding;
    entries[i].visibility = WGPUShaderStage_Compute;
    if (binding == 0 || binding == 1 || binding == 7 || binding == 10) {
      entries[i].texture.sampleType = binding == 1 ? WGPUTextureSampleType_Uint : WGPUTextureSampleType_Float;
      entries[i].texture.viewDimension = WGPUTextureViewDimension_2D;
    } else if (binding == 8) {
      entries[i].sampler.type = WGPUSamplerBindingType_Filtering;
    } else {
      int uniform = binding == 3 || binding == 11 || binding == 13;
      entries[i].buffer.type = uniform ? WGPUBufferBindingType_Uniform :
        binding == 2 ? WGPUBufferBindingType_ReadOnlyStorage : WGPUBufferBindingType_Storage;
      if (binding == 3) entries[i].buffer.minBindingSize = sizeof(StageUniform);
      if (binding == 13) entries[i].buffer.minBindingSize = 16;
      if (binding == 11) entries[i].buffer.minBindingSize = 192;
    }
  }
  WGPUBindGroupLayoutDescriptor desc = WGPU_BIND_GROUP_LAYOUT_DESCRIPTOR_INIT;
  desc.entryCount = count; desc.entries = entries;
  WGPUBindGroupLayout group = wgpuDeviceCreateBindGroupLayout(r->device, &desc);
  WGPUPipelineLayoutDescriptor pipeline = WGPU_PIPELINE_LAYOUT_DESCRIPTOR_INIT;
  pipeline.bindGroupLayoutCount = 1; pipeline.bindGroupLayouts = &group;
  WGPUPipelineLayout result = wgpuDeviceCreatePipelineLayout(r->device, &pipeline);
  DROP(BindGroupLayout, group);
  return result;
}

API int avatar_gpu_texture(Renderer *r, int index, int width, int height,
                           const unsigned char *rgba);

static int request_device(Renderer *r, WGPUAdapter adapter, double deadline) {
  WGPULimits required = WGPU_LIMITS_INIT;
  required.maxColorAttachmentBytesPerSample = 16;
  required.maxStorageBuffersPerShaderStage = 4;
  WGPUDeviceDescriptor device = WGPU_DEVICE_DESCRIPTOR_INIT;
  device.requiredLimits = &required;
  device.uncapturedErrorCallbackInfo = (WGPUUncapturedErrorCallbackInfo){
      .callback = device_error, .userdata1 = (void *)r->lifecycle.token};
  device.deviceLostCallbackInfo =
      (WGPUDeviceLostCallbackInfo){.mode = WGPUCallbackMode_AllowSpontaneous,
                                   .callback = device_lost,
                                   .userdata1 = (void *)r->lifecycle.token};
  wgpuAdapterRequestDevice(
      adapter, &device,
      (WGPURequestDeviceCallbackInfo){.mode = WGPUCallbackMode_AllowProcessEvents,
                                      .callback = device_requested,
                                      .userdata1 = (void *)r->lifecycle.token});
  double creation_deadline = fmin(deadline, monotonic_seconds() + 10.);
  while (atomic_load(&r->lifecycle.phase) == DEVICE_CREATING) {
    wgpuInstanceProcessEvents(r->instance);
    if (monotonic_seconds() >= creation_deadline) {
      fail(r, "GPU device creation timed out.");
      break;
    }
    yield_readback();
  }
  if (atomic_load(&r->lifecycle.phase) != DEVICE_READY) return 0;
  r->device = r->lifecycle.requested_device;
  r->lifecycle.requested_device = NULL;
  return 1;
}

static int adapter_score(WGPUAdapter adapter, WGPUAdapterInfo info, const char *selector,
                         const char *wsl_name, int wsl_discrete) {
  WGPULimits limits = WGPU_LIMITS_INIT;
  if (wgpuAdapterGetLimits(adapter, &limits) != WGPUStatus_Success ||
      limits.maxComputeInvocationsPerWorkgroup < 128 || limits.maxComputeWorkgroupSizeX < 128 ||
      limits.maxComputeWorkgroupStorageSize < 12288 || limits.maxStorageBuffersPerShaderStage < 4 ||
      limits.maxColorAttachmentBytesPerSample < 16)
    return -1;
  int gl = info.backendType == WGPUBackendType_OpenGL || info.backendType == WGPUBackendType_OpenGLES;
  int discrete = info.adapterType == WGPUAdapterType_DiscreteGPU;
  int software = info.adapterType == WGPUAdapterType_CPU;
  int wsl_hardware = gl && !software && wsl_name[0] &&
      gpu_name_contains(info.device.data, info.device.length, wsl_name);
  if (wsl_hardware) discrete = wsl_discrete;
  if (gpu_keyword(selector, "discrete") ? !discrete :
      gpu_keyword(selector, "cpu") ? !software :
      !gpu_keyword(selector, "auto") &&
        !gpu_name_contains(info.device.data, info.device.length, selector))
    return -1;
  int score = discrete ? 35 : !software ? 25 : 5;
  return score + (gl ? 0 : 5);
}

static int choose_device(Renderer *r, const char *selector, const char *wsl_name, int wsl_discrete) {
  size_t count = wgpuInstanceEnumerateAdapters(r->instance, NULL, NULL);
  WGPUAdapter *adapters = calloc(count ? count : 1, sizeof(*adapters));
  int *scores = calloc(count ? count : 1, sizeof(*scores));
  if (!adapters || !scores) {
    free(adapters);
    free(scores);
    return fail(r, "Adapter allocation failed.");
  }
  wgpuInstanceEnumerateAdapters(r->instance, NULL, adapters);
  char available[2048] = "";
  for (size_t i = 0; i < count; i++) {
    WGPUAdapterInfo info = WGPU_ADAPTER_INFO_INIT;
    wgpuAdapterGetInfo(adapters[i], &info);
    scores[i] = adapter_score(adapters[i], info, selector, wsl_name, wsl_discrete);
    size_t used = strlen(available);
    snprintf(available + used, sizeof(available) - used, "%s%.*s",
             used ? "; " : "", (int)info.device.length, info.device.data);
    wgpuAdapterInfoFreeMembers(info);
  }

  char last_error[768] = "";
  double deadline = monotonic_seconds() + 30.;
  for (int score = 40; score >= 5 && !r->adapter; score -= 5) {
    for (size_t i = 0; i < count && !r->adapter; i++) {
      if (scores[i] != score || monotonic_seconds() >= deadline) continue;
      if (request_device(r, adapters[i], deadline)) {
        WGPUAdapterInfo info = WGPU_ADAPTER_INFO_INIT;
        wgpuAdapterGetInfo(adapters[i], &info);
        r->software_adapter = info.adapterType == WGPUAdapterType_CPU;
        snprintf(r->description, sizeof(r->description), "wgpu %s | %.*s",
                 info.backendType == WGPUBackendType_Vulkan ? "Vulkan" :
                 info.backendType == WGPUBackendType_D3D12 ? "D3D12" :
                 info.backendType == WGPUBackendType_Metal ? "Metal" : "GL",
                 (int)info.device.length, info.device.data);
        wgpuAdapterInfoFreeMembers(info);
        r->adapter = adapters[i];
        adapters[i] = NULL;
      } else {
        /* Unregister before destroying a failed device. Late callbacks cannot reach the next attempt. */
        device_state_close(&r->lifecycle);
        snprintf(last_error, sizeof(last_error), "%.767s", r->lifecycle.error);
        if (r->lifecycle.requested_device) wgpuDeviceDestroy(r->lifecycle.requested_device);
        DROP(Device, r->lifecycle.requested_device);
        if (!device_state_init(&r->lifecycle)) score = 0;
      }
    }
  }
  for (size_t i = 0; i < count; i++) DROP(Adapter, adapters[i]);
  free(adapters);
  free(scores);
  if (r->adapter) return 1;

  char message[4096];
  snprintf(message, sizeof(message), "No compatible avatar adapter for '%s'. Visible adapters: %s.%s%s",
           selector, available[0] ? available : "none", last_error[0] ? " " : "", last_error);
  return fail(r, message);
}

API Renderer *avatar_gpu_create(const char *directory, int textures,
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
  if (!selector || !selector[0]) selector = getenv("GALATEA_GPU");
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
  r->materials = calloc((size_t)materials, sizeof(Material));
  if (!r->textures || !r->materials) {
    fail(r, "Model allocation failed.");
    goto failed;
  }
  const char *backend = getenv("GALATEA_GPU_BACKEND");
#ifdef __linux__
  if (getenv("WSL_DISTRO_NAME") && access("/dev/dxg", R_OK | W_OK) == 0 &&
      (!backend || !strcmp(backend, "auto") || !strcmp(backend, "gl")) &&
      !gpu_keyword(selector, "cpu")) {
    const char *preferred = gpu_keyword(selector, "auto")
      ? getenv("MESA_D3D12_DEFAULT_ADAPTER_NAME") : selector;
    int found = avatar_wsl_choose_gpu(preferred && preferred[0] ? preferred : selector,
                                      wsl_name, sizeof(wsl_name), &wsl_discrete);
    if (!found && preferred && gpu_keyword(selector, "auto"))
      found = avatar_wsl_choose_gpu(selector, wsl_name, sizeof(wsl_name), &wsl_discrete);
    if (found && (setenv("EGL_PLATFORM", "surfaceless", 0) ||
                  setenv("GALLIUM_DRIVER", "d3d12", 0) ||
                  setenv("MESA_D3D12_DEFAULT_ADAPTER_NAME", wsl_name, 1))) {
      fail(r, "Could not configure the process-local WSL GPU selection.");
      goto failed;
    }
  }
#endif
  WGPUInstanceExtras extras = {.chain.sType =
                                   (WGPUSType)WGPUSType_InstanceExtras};
#ifdef __linux__
  if (getenv("WSL_DISTRO_NAME") && !wsl_name[0])
    extras.backends = WGPUInstanceBackend_Vulkan;
#endif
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
  if (!r->instance) {
    fail(r, "WebGPU instance creation failed.");
    goto failed;
  }
  if (!choose_device(r, selector, wsl_name, wsl_discrete)) goto failed;
  r->backdrop_rgb = 0x070B10u;
  r->foreground_rgb = 0xE8F6F5u;
  r->limits = (WGPULimits)WGPU_LIMITS_INIT;
  wgpuDeviceGetLimits(r->device, &r->limits);
  r->queue = wgpuDeviceGetQueue(r->device);
  WGPUShaderModule module = shader(r, directory, "scene.wgsl", 0);
  if (!module || atomic_load(&r->lifecycle.failed)) {
    DROP(ShaderModule, module);
    goto failed;
  }
  r->scene_layout = scene_layout(r, 1);
  r->shadow_layout = scene_layout(r, 0);
  r->scene = pipeline_variant(r, module, 0, 2.5f, WGPUCullMode_None, 0);
  r->scene_cutout_cull = pipeline_variant(r, module, 0, 2.5f, WGPUCullMode_Back, 0);
  r->scene_opaque = pipeline_variant(r, module, 0, 2.5f, WGPUCullMode_None, 1);
  r->scene_opaque_cull = pipeline_variant(r, module, 0, 2.5f, WGPUCullMode_Back, 1);
  r->outline = pipeline(r, module, 6, 2.5f);
  r->translucent_back = pipeline(r, module, 1, 2.5f);
  r->translucent = pipeline(r, module, 2, 2.5f);
  r->brow_bleed = pipeline(r, module, 7, 2.5f);
  r->transparent_pick = pipeline_variant(r, module, 3, 2.5f, WGPUCullMode_None, 0);
  r->picking_cutout_cull = pipeline_variant(r, module, 3, 2.5f, WGPUCullMode_Back, 0);
  r->picking_opaque = pipeline_variant(r, module, 3, 2.5f, WGPUCullMode_None, 1);
  r->picking_opaque_cull = pipeline_variant(r, module, 3, 2.5f, WGPUCullMode_Back, 1);
  r->shadow_shader = module;
  if (atomic_load(&r->lifecycle.failed))
    goto failed;
  module = shader(r, directory, "bloom.wgsl", 0);
  if (!module || atomic_load(&r->lifecycle.failed)) {
    DROP(ShaderModule, module);
    goto failed;
  }
  r->bloom_layout = bloom_pipeline_layout(r, &r->bloom_pipeline, &r->bloom_up_pipeline, module);
  DROP(ShaderModule, module);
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
  module = shader(r, directory, "adaptive.wgsl", 1);
  if (!module || atomic_load(&r->lifecycle.failed)) {
    DROP(ShaderModule, module);
    goto failed;
  }
  WGPUComputePipelineDescriptor compute = WGPU_COMPUTE_PIPELINE_DESCRIPTOR_INIT;
  r->adaptive_layout = compute_layout(r, fit_bindings, FIT_BINDINGS);
  r->resolve_layout = compute_layout(r, resolve_bindings, RESOLVE_BINDINGS);
  compute.layout = r->adaptive_layout;
  compute.compute.module = module;
  compute.compute.entryPoint = S("main");
  r->adaptive = wgpuDeviceCreateComputePipeline(r->device, &compute);
  DROP(ShaderModule, module);
  if (atomic_load(&r->lifecycle.failed)) goto failed;
  module = shader(r, directory, "resolve.wgsl", 1);
  if (!module || atomic_load(&r->lifecycle.failed)) { DROP(ShaderModule,module); goto failed; }
  compute.compute.module=module;
  compute.layout = r->resolve_layout;
  r->resolve=wgpuDeviceCreateComputePipeline(r->device,&compute);
  compute.compute.entryPoint = S("downsample");
  r->downsample=wgpuDeviceCreateComputePipeline(r->device,&compute);
  compute.compute.entryPoint = S("main");
  DROP(ShaderModule,module);
  module = shader(r, directory, "skinning.wgsl", 0);
  if (!module || atomic_load(&r->lifecycle.failed)) { DROP(ShaderModule,module); goto failed; }
  compute.layout = NULL;
  compute.compute.module = module;
  r->skinning = wgpuDeviceCreateComputePipeline(r->device, &compute);
  DROP(ShaderModule,module);
  if (atomic_load(&r->lifecycle.failed)) goto failed;
  r->uniform =
      buffer(r, 192, WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, NULL);
  r->options =
      buffer(r, sizeof(StageUniform), WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, NULL);
  for (int i = 0; i < 2 * BLOOM_LEVELS; i++)
    r->bloom_params[i] = buffer(r, 16, WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, NULL);
  r->sample_params =
      buffer(r, 16, WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, NULL);
  r->graphics_params =
      buffer(r, 16, WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, NULL);
  WGPUBindGroupEntry entry = WGPU_BIND_GROUP_ENTRY_INIT;
  entry.binding = 0;
  entry.buffer = r->uniform;
  entry.size = 192;
  WGPUBindGroupLayout layout =
      wgpuRenderPipelineGetBindGroupLayout(r->scene, 0);
  r->scene_group = bind(r, layout, &entry, 1);
  DROP(BindGroupLayout, layout);
  {
    float init_len = sqrtf(0.35f * 0.35f + 0.45f * 0.45f + 0.82f * 0.82f);
    float defaults[16] = {-0.35f / init_len, 0.45f / init_len, -0.82f / init_len, 1.2f,
                          0.34f, 0.14f, 0.f, 1.f, 0.f, 0.f, 0.f, 1.f, 0.f, 0.f, 0.f, 0.f};
    memcpy(r->lighting, defaults, sizeof(defaults));
  }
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
  WGPUSamplerDescriptor clamp_sampler=WGPU_SAMPLER_DESCRIPTOR_INIT;
  clamp_sampler.addressModeU=clamp_sampler.addressModeV=WGPUAddressMode_ClampToEdge;
  clamp_sampler.minFilter=clamp_sampler.magFilter=WGPUFilterMode_Linear;
  r->linear_clamp=wgpuDeviceCreateSampler(r->device,&clamp_sampler);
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
  r->flat_normal = texture(r, 1, 1, 1, WGPUTextureFormat_RGBA8Unorm,
                           WGPUTextureUsage_TextureBinding | WGPUTextureUsage_CopyDst);
  if (!r->flat_normal.texture) goto failed;
  {
    unsigned char flat[4] = {128, 128, 255, 255};
    WGPUTexelCopyTextureInfo dest = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
    dest.texture = r->flat_normal.texture;
    WGPUTexelCopyBufferLayout bl = WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
    bl.bytesPerRow = 4; bl.rowsPerImage = 1;
    WGPUExtent3D ext = {1, 1, 1};
    wgpuQueueWriteTexture(r->queue, &dest, flat, 4, &bl, &ext);
  }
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

API int avatar_gpu_is_software(Renderer *r) { return r->software_adapter; }

API int avatar_gpu_visuals(Renderer *r, int mode, uint32_t color_mode,
                           uint32_t backdrop_rgb, uint32_t foreground_rgb) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (mode < 0 || mode > 2 || color_mode > 1 ||
      backdrop_rgb > 0xFFFFFFu || foreground_rgb > 0xFFFFFFu)
    return fail(r, "Invalid avatar visual options.");
  if (r->mode != (uint32_t)mode || r->color_mode != color_mode ||
      r->backdrop_rgb != backdrop_rgb || r->foreground_rgb != foreground_rgb) {
    r->mode = (uint32_t)mode;
    r->color_mode = color_mode;
    r->backdrop_rgb = backdrop_rgb;
    r->foreground_rgb = foreground_rgb;
    r->history = 0;
  }
  return 1;
}

/* Replace the default packaged coverage atlas with a runtime font-calibrated atlas. */
API int avatar_gpu_glyphs(Renderer *r, const unsigned char *bytes, int length) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (r->readback) return fail(r, "A readback is already pending.");
  if (!bytes || length < 16) return fail(r, "Invalid custom glyph atlas buffer.");
  size_t gpu_bytes = 0;
  uint32_t *decoded = glyph_atlas_decode(bytes, (size_t)length, &gpu_bytes);
  if (!decoded) return fail(r, "Invalid or unsupported custom glyph atlas.");
  if (gpu_bytes > r->limits.maxStorageBufferBindingSize || gpu_bytes > r->limits.maxBufferSize) {
    free(decoded);
    return fail(r, "Custom glyph atlas exceeds GPU buffer limits.");
  }
  clear_targets(r);
  DROP(Buffer, r->glyphs);
  r->glyph_bytes = gpu_bytes;
  r->glyphs = buffer(r, gpu_bytes, WGPUBufferUsage_Storage | WGPUBufferUsage_CopyDst, decoded);
  free(decoded);
  return !atomic_load(&r->lifecycle.failed);
}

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
  r->vertices = buffer(r, (size_t)vertices * VERTEX_STRIDE,
                       WGPUBufferUsage_Vertex | WGPUBufferUsage_Storage, NULL);
  r->indices = buffer(r, (size_t)count * 4,
                      WGPUBufferUsage_Index | WGPUBufferUsage_CopyDst, indices);
  return !atomic_load(&r->lifecycle.failed);
}

/* Upload immutable skinning inputs once. Morph entries are CSR lists per vertex (position + UV). */
API int avatar_gpu_skinning(Renderer *r, const uint32_t *rest, int vertex_count,
                            const uint32_t *morphs, int entries, int bones, int morph_count) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!rest || !morphs || vertex_count != r->vertex_count || bones < 1 || bones > 1000000 ||
      morph_count < 0 || morph_count > 10000 || entries < 0)
    return fail(r,"Invalid skinning input counts.");
  size_t rest_size=(size_t)vertex_count*128, morph_size=(size_t)(entries ? entries : 1)*16;
  size_t pose_size=((size_t)bones*20+4+(size_t)morph_count)*4;
  size_t skinned_size=(size_t)vertex_count*VERTEX_STRIDE;
  if (rest_size>r->limits.maxStorageBufferBindingSize || morph_size>r->limits.maxStorageBufferBindingSize ||
      pose_size>r->limits.maxStorageBufferBindingSize || skinned_size>r->limits.maxStorageBufferBindingSize ||
      (uint64_t)((vertex_count+63)/64)>r->limits.maxComputeWorkgroupsPerDimension)
    return fail(r,"Skinning buffers exceed device limits.");
  for (int i=0;i<vertex_count;i++) {
    const uint32_t *v=rest+(size_t)i*32;
    if ((uint64_t)v[16]+v[17]>(uint64_t)entries) return fail(r,"Invalid per-vertex Morph range.");
    for(int j=0;j<4;j++) if(v[8+j]>=(uint32_t)bones) return fail(r,"Invalid skinning bone index.");
    for(int j=0;j<32;j++) if(j<7 || (j>=12 && j<16) || j>=18) {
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
    if((morphs[(size_t)i*4+3] & 0x7fffffffu)>=(uint32_t)morph_count) return fail(r,"Invalid Morph index.");
    for(int j=0;j<3;j++) {float v;memcpy(&v,morphs+(size_t)i*4+j,4);
      if(!isfinite(v)) return fail(r,"Non-finite Morph delta.");}
  }
  DROP(BindGroup,r->skinning_group);DROP(Buffer,r->rest_vertices);DROP(Buffer,r->morphs);DROP(Buffer,r->pose);
  r->rest_vertices=buffer(r,rest_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,rest);
  r->morphs=buffer(r,morph_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,morphs);
  r->pose=buffer(r,pose_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,NULL);
  WGPUBindGroupEntry bindings[4];
  WGPUBuffer buffers[4]={r->rest_vertices,r->morphs,r->pose,r->vertices};
  size_t sizes[4]={rest_size,morph_size,pose_size,skinned_size};
  for(int i=0;i<4;i++) {bindings[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
    bindings[i].binding=(uint32_t)i;bindings[i].buffer=buffers[i];bindings[i].size=sizes[i];}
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

static float g_decode_lut[256];
static unsigned char g_encode_lut[16385];
static atomic_int g_srgb_lut_state = 0;

static void ensure_srgb_luts(void) {
  if (atomic_load_explicit(&g_srgb_lut_state, memory_order_acquire) == 2) return;
  int expected = 0;
  if (atomic_compare_exchange_strong(&g_srgb_lut_state, &expected, 1)) {
    for (int i = 0; i < 256; i++) g_decode_lut[i] = srgb_decode((float)i / 255.f);
    for (int i = 0; i <= 16384; i++)
      g_encode_lut[i] = (unsigned char)(srgb_encode((float)i / 16384.f) * 255.f + 0.5f);
    atomic_store_explicit(&g_srgb_lut_state, 2, memory_order_release);
  } else {
    while (atomic_load_explicit(&g_srgb_lut_state, memory_order_acquire) != 2)
      yield_readback();
  }
}

static unsigned char *ensure_tex_encoded(Renderer *r, size_t needed) {
  if (needed <= r->tex_encoded_cap) return r->tex_encoded;
  unsigned char *next = realloc(r->tex_encoded, needed);
  if (!next) return NULL;
  r->tex_encoded = next;
  r->tex_encoded_cap = needed;
  return next;
}

static float *ensure_tex_linear(Renderer *r, size_t float_count) {
  if (float_count <= r->tex_linear_cap) return r->tex_linear;
  float *next = realloc(r->tex_linear, float_count * sizeof(float));
  if (!next) return NULL;
  r->tex_linear = next;
  r->tex_linear_cap = float_count;
  return next;
}

/* Process-cached LUTs, zero-copy opaque base upload, and quarter-size level-1 downsample. */
API int avatar_gpu_texture(Renderer *r, int index, int width, int height,
                           const unsigned char *rgba) {
  if (index < 0 || index > r->texture_count || width < 1 || height < 1 ||
      width > (int)r->limits.maxTextureDimension2D ||
      height > (int)r->limits.maxTextureDimension2D)
    return fail(r, "Invalid texture size or index.");
  ensure_srgb_luts();
  int levels = 1;
  for (int n = width > height ? width : height; n > 1; n /= 2) levels++;
  free_texture(&r->textures[index]);
  r->textures[index] = texture(r, width, height, levels, WGPUTextureFormat_RGBA8UnormSrgb,
              WGPUTextureUsage_TextureBinding | WGPUTextureUsage_CopyDst);
  size_t bytes = (size_t)width * height * 4;
  unsigned char min_a = 255, max_a = 0;
  for (size_t i = 3; i < bytes; i += 4) {
    unsigned char a = rgba[i];
    if (a < min_a) min_a = a;
    if (a > max_a) max_a = a;
  }
  r->textures[index].alpha_min = (float)min_a / 255.f;
  r->textures[index].alpha_max = (float)max_a / 255.f;
  int all_opaque = (min_a == 255);

  // Level 0: upload directly from rgba when fully opaque; otherwise premultiply into reusable scratch.
  const unsigned char *level0_src = rgba;
  if (!all_opaque) {
    unsigned char *encoded0 = ensure_tex_encoded(r, bytes);
    if (!encoded0) return fail(r, "Texture staging allocation failed.");
    if (max_a == 0) {
      memset(encoded0, 0, bytes);
    } else {
      for (size_t i = 0; i < bytes; i += 4) {
        unsigned char a_byte = rgba[i + 3];
        if (a_byte == 255) {
          memcpy(encoded0 + i, rgba + i, 4);
        } else if (a_byte == 0) {
          memset(encoded0 + i, 0, 4);
        } else {
          float alpha = (float)a_byte * (1.f / 255.f);
          encoded0[i]     = g_encode_lut[(int)(g_decode_lut[rgba[i]] * alpha * 16384.f + 0.5f)];
          encoded0[i + 1] = g_encode_lut[(int)(g_decode_lut[rgba[i + 1]] * alpha * 16384.f + 0.5f)];
          encoded0[i + 2] = g_encode_lut[(int)(g_decode_lut[rgba[i + 2]] * alpha * 16384.f + 0.5f)];
          encoded0[i + 3] = a_byte;
        }
      }
    }
    level0_src = encoded0;
  }
  {
    WGPUTexelCopyTextureInfo dest = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
    dest.texture = r->textures[index].texture; dest.mipLevel = 0;
    WGPUTexelCopyBufferLayout layout = WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
    layout.bytesPerRow = (uint32_t)width * 4; layout.rowsPerImage = (uint32_t)height;
    WGPUExtent3D extent = {(uint32_t)width, (uint32_t)height, 1};
    wgpuQueueWriteTexture(r->queue, &dest, level0_src, bytes, &layout, &extent);
  }
  if (levels <= 1) return !atomic_load(&r->lifecycle.failed);

  // Downsample level 0 -> level 1 directly from rgba into quarter-size reusable float buffer.
  int nw = width > 1 ? width / 2 : 1, nh = height > 1 ? height / 2 : 1;
  size_t mip1_floats = (size_t)nw * nh * 4;
  unsigned char *encoded = ensure_tex_encoded(r, mip1_floats);
  float *linear = ensure_tex_linear(r, mip1_floats);
  if (!encoded || !linear) return fail(r, "Texture staging allocation failed.");

  if (nw * 2 == width && nh * 2 == height) {
    if (all_opaque) {
      for (int y = 0; y < nh; y++) {
        const unsigned char *row0 = rgba + (size_t)(y * 2) * width * 4;
        const unsigned char *row1 = rgba + (size_t)(y * 2 + 1) * width * 4;
        float *dst = linear + (size_t)y * nw * 4;
        for (int x = 0; x < nw; x++) {
          const unsigned char *p00 = row0 + x * 8, *p01 = p00 + 4;
          const unsigned char *p10 = row1 + x * 8, *p11 = p10 + 4;
          dst[x * 4]     = (g_decode_lut[p00[0]] + g_decode_lut[p01[0]] + g_decode_lut[p10[0]] + g_decode_lut[p11[0]]) * 0.25f;
          dst[x * 4 + 1] = (g_decode_lut[p00[1]] + g_decode_lut[p01[1]] + g_decode_lut[p10[1]] + g_decode_lut[p11[1]]) * 0.25f;
          dst[x * 4 + 2] = (g_decode_lut[p00[2]] + g_decode_lut[p01[2]] + g_decode_lut[p10[2]] + g_decode_lut[p11[2]]) * 0.25f;
          dst[x * 4 + 3] = 1.f;
        }
      }
    } else {
      for (int y = 0; y < nh; y++) {
        const unsigned char *row0 = rgba + (size_t)(y * 2) * width * 4;
        const unsigned char *row1 = rgba + (size_t)(y * 2 + 1) * width * 4;
        float *dst = linear + (size_t)y * nw * 4;
        for (int x = 0; x < nw; x++) {
          const unsigned char *p00 = row0 + x * 8, *p01 = p00 + 4;
          const unsigned char *p10 = row1 + x * 8, *p11 = p10 + 4;
          float a00 = (float)p00[3] * (1.f / 255.f), a01 = (float)p01[3] * (1.f / 255.f);
          float a10 = (float)p10[3] * (1.f / 255.f), a11 = (float)p11[3] * (1.f / 255.f);
          dst[x * 4]     = (g_decode_lut[p00[0]] * a00 + g_decode_lut[p01[0]] * a01 + g_decode_lut[p10[0]] * a10 + g_decode_lut[p11[0]] * a11) * 0.25f;
          dst[x * 4 + 1] = (g_decode_lut[p00[1]] * a00 + g_decode_lut[p01[1]] * a01 + g_decode_lut[p10[1]] * a10 + g_decode_lut[p11[1]] * a11) * 0.25f;
          dst[x * 4 + 2] = (g_decode_lut[p00[2]] * a00 + g_decode_lut[p01[2]] * a01 + g_decode_lut[p10[2]] * a10 + g_decode_lut[p11[2]] * a11) * 0.25f;
          dst[x * 4 + 3] = (a00 + a01 + a10 + a11) * 0.25f;
        }
      }
    }
  } else {
    for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) {
      float sum0 = 0.f, sum1 = 0.f, sum2 = 0.f, sum3 = 0.f; int n = 0;
      for (int sy = y * height / nh; sy < (y + 1) * height / nh; sy++)
        for (int sx = x * width / nw; sx < (x + 1) * width / nw; sx++) {
          const unsigned char *p = rgba + ((size_t)sy * width + sx) * 4;
          float a = (float)p[3] * (1.f / 255.f);
          sum0 += g_decode_lut[p[0]] * a;
          sum1 += g_decode_lut[p[1]] * a;
          sum2 += g_decode_lut[p[2]] * a;
          sum3 += a;
          n++;
        }
      float inv = 1.f / (float)n;
      float *dst = linear + ((size_t)y * nw + x) * 4;
      dst[0] = sum0 * inv; dst[1] = sum1 * inv; dst[2] = sum2 * inv; dst[3] = sum3 * inv;
    }
  }
  width = nw; height = nh;

  for (int level = 1; level < levels; level++) {
    size_t level_bytes = (size_t)width * height * 4;
    if (all_opaque) {
      for (size_t i = 0; i < level_bytes; i += 4) {
        encoded[i]     = g_encode_lut[(int)(fmaxf(0.f, fminf(1.f, linear[i])) * 16384.f + 0.5f)];
        encoded[i + 1] = g_encode_lut[(int)(fmaxf(0.f, fminf(1.f, linear[i + 1])) * 16384.f + 0.5f)];
        encoded[i + 2] = g_encode_lut[(int)(fmaxf(0.f, fminf(1.f, linear[i + 2])) * 16384.f + 0.5f)];
        encoded[i + 3] = 255;
      }
    } else {
      for (size_t i = 0; i < level_bytes; i += 4) {
        for (int c = 0; c < 3; c++) {
          int idx = (int)(fmaxf(0.f, fminf(1.f, linear[i + c])) * 16384.f + 0.5f);
          encoded[i + c] = g_encode_lut[idx];
        }
        encoded[i + 3] = (unsigned char)(linear[i + 3] * 255.f + 0.5f);
        float alpha = (float)encoded[i + 3] * (1.f / 255.f);
        r->textures[index].alpha_min = fminf(r->textures[index].alpha_min, alpha);
        r->textures[index].alpha_max = fmaxf(r->textures[index].alpha_max, alpha);
      }
    }
    WGPUTexelCopyTextureInfo dest = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
    dest.texture = r->textures[index].texture; dest.mipLevel = (uint32_t)level;
    WGPUTexelCopyBufferLayout layout = WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
    layout.bytesPerRow = (uint32_t)width * 4; layout.rowsPerImage = (uint32_t)height;
    WGPUExtent3D extent = {(uint32_t)width, (uint32_t)height, 1};
    wgpuQueueWriteTexture(r->queue, &dest, encoded, level_bytes, &layout, &extent);
    nw = width > 1 ? width / 2 : 1; nh = height > 1 ? height / 2 : 1;
    if (level + 1 < levels) {
      if (nw * 2 == width && nh * 2 == height) {
        for (int y = 0; y < nh; y++) {
          const float *row0 = linear + (size_t)(y * 2) * width * 4;
          const float *row1 = linear + (size_t)(y * 2 + 1) * width * 4;
          float *dst = linear + (size_t)y * nw * 4;
          for (int x = 0; x < nw; x++) {
            const float *p00 = row0 + x * 8, *p01 = p00 + 4;
            const float *p10 = row1 + x * 8, *p11 = p10 + 4;
            for (int c = 0; c < 4; c++)
              dst[x * 4 + c] = (p00[c] + p01[c] + p10[c] + p11[c]) * 0.25f;
          }
        }
      } else {
        for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) for (int c = 0; c < 4; c++) {
          float sum = 0.f; int n = 0;
          for (int sy = y * height / nh; sy < (y + 1) * height / nh; sy++)
            for (int sx = x * width / nw; sx < (x + 1) * width / nw; sx++) {
              sum += linear[((size_t)sy * width + sx) * 4 + c]; n++;
            }
          linear[((size_t)y * nw + x) * 4 + c] = sum / (float)n;
        }
      }
    }
    width = nw; height = nh;
  }
  return !atomic_load(&r->lifecycle.failed);
}

static void bind_material(Renderer *r, Material *m) {
  WGPUBindGroupEntry entries[8];
  for (int i = 0; i < 8; i++) {
    entries[i] = (WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
    entries[i].binding = (uint32_t)i;
  }
  entries[0].textureView = r->textures[m->texture < 0 ? r->texture_count : m->texture].view;
  entries[1].sampler = r->sampler;
  entries[2].buffer = m->buffer;
  entries[2].size = sizeof(m->data);
  entries[3].textureView = r->textures[m->sphere < 0 ? r->texture_count : m->sphere].view;
  entries[4].textureView = r->textures[m->toon < 0 ? r->texture_count : m->toon].view;
  entries[5].textureView = m->roughness.view ? m->roughness.view : r->textures[r->texture_count].view;
  entries[6].textureView = m->normal_map.view ? m->normal_map.view : r->flat_normal.view;
  entries[7].textureView = m->sdf_map.view ? m->sdf_map.view : r->textures[r->texture_count].view;
  DROP(BindGroup, m->group);
  WGPUBindGroupLayout layout = wgpuRenderPipelineGetBindGroupLayout(r->scene, 1);
  m->group = bind(r, layout, entries, 8);
  DROP(BindGroupLayout, layout);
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
  m->alpha_scale = diffuse[3];
  m->alpha_add = 0.f;
  free_texture(&m->roughness);
  free_texture(&m->normal_map);
  free_texture(&m->sdf_map);
  memcpy(m->diffuse, diffuse, 16);
  float data[68] = {0};
  data[0] = srgb_decode(diffuse[0]);
  data[1] = srgb_decode(diffuse[1]);
  data[2] = srgb_decode(diffuse[2]);
  data[3] = diffuse[3];
  data[4] = (float)index;
  data[7] = 1.f;    /* default selfShadow = 1.0 */
  data[9] = 0.55f;  /* default unprofiled Studio outlineTint = 0.55 */
  data[12] = 1.f;
  data[60] = 1.f; data[61] = 1.f; data[62] = 1.f; data[63] = diffuse[3];
  memcpy(m->data, data, sizeof(data));
  DROP(BindGroup, m->group);
  DROP(Buffer, m->buffer);
  m->buffer =
      buffer(r, sizeof(m->data), WGPUBufferUsage_Uniform | WGPUBufferUsage_CopyDst, data);
  bind_material(r, m);
  return !atomic_load(&r->lifecycle.failed);
}

static int upload_single_channel_map(Renderer *r, Texture *out_tex, int width, int height, const unsigned char *values, int squared_domain) {
  if (!values || width < 1 || height < 1 || width > 4096 || height > 4096 ||
      width > (int)r->limits.maxTextureDimension2D || height > (int)r->limits.maxTextureDimension2D)
    return fail(r, "Invalid control map size or data.");
  size_t count = (size_t)width * height;
  unsigned char *encoded = malloc(count);
  float *work = malloc(count * sizeof(float));
  uint32_t *weights = malloc(count * sizeof(uint32_t));
  if (!encoded || !work || !weights) {
    free(encoded); free(work); free(weights);
    return fail(r, "Control map staging allocation failed.");
  }
  for (size_t i = 0; i < count; i++) {
    float v = (float)values[i] / 255.f;
    work[i] = squared_domain ? v * v : v;
    weights[i] = 1;
  }
  int levels = 1;
  for (int n = width > height ? width : height; n > 1; n /= 2) levels++;
  Texture uploaded = texture(r, width, height, levels, WGPUTextureFormat_R8Unorm,
                             WGPUTextureUsage_TextureBinding | WGPUTextureUsage_CopyDst);
  for (int level = 0; level < levels && !atomic_load(&r->lifecycle.failed); level++) {
    for (size_t i = 0; i < (size_t)width * height; i++) {
      float val = squared_domain ? sqrtf(work[i]) : work[i];
      encoded[i] = (unsigned char)(fminf(1.f, fmaxf(0.f, val)) * 255.f + 0.5f);
    }
    WGPUTexelCopyTextureInfo dest = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
    dest.texture = uploaded.texture; dest.mipLevel = (uint32_t)level;
    WGPUTexelCopyBufferLayout layout = WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
    layout.bytesPerRow = (uint32_t)width; layout.rowsPerImage = (uint32_t)height;
    WGPUExtent3D extent = {(uint32_t)width, (uint32_t)height, 1};
    wgpuQueueWriteTexture(r->queue, &dest, encoded, (size_t)width * height, &layout, &extent);
    int nw = width > 1 ? width / 2 : 1, nh = height > 1 ? height / 2 : 1;
    if (level + 1 < levels) {
      for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) {
        float sum = 0.f; uint32_t n = 0;
        for (int sy = y * height / nh; sy < (y + 1) * height / nh; sy++)
          for (int sx = x * width / nw; sx < (x + 1) * width / nw; sx++) {
            size_t source = (size_t)sy * width + sx;
            sum += work[source] * (float)weights[source]; n += weights[source];
          }
        work[(size_t)y * nw + x] = sum / (float)n;
        weights[(size_t)y * nw + x] = n;
      }
    }
    width = nw; height = nh;
  }
  free(encoded); free(work); free(weights);
  if (atomic_load(&r->lifecycle.failed)) { free_texture(&uploaded); return 0; }
  free_texture(out_tex);
  *out_tex = uploaded;
  return 1;
}

API int avatar_gpu_roughness(Renderer *r, int index, int width, int height, const unsigned char *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (index < 0 || index >= r->material_count || !r->materials[index].buffer)
    return fail(r, "Invalid roughness material index.");
  Material *m = &r->materials[index];
  if (width == 0 && height == 0 && !values) {
    free_texture(&m->roughness); m->data[27] = 0;
    wgpuQueueWriteBuffer(r->queue, m->buffer, 0, m->data, sizeof(m->data));
    bind_material(r, m); r->history = 0; return !atomic_load(&r->lifecycle.failed);
  }
  if (!upload_single_channel_map(r, &m->roughness, width, height, values, 1)) return 0;
  m->data[27] = 1;
  wgpuQueueWriteBuffer(r->queue, m->buffer, 0, m->data, sizeof(m->data));
  bind_material(r, m); r->history = 0;
  return !atomic_load(&r->lifecycle.failed);
}

API int avatar_gpu_sdf_map(Renderer *r, int index, int width, int height, const unsigned char *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (index < 0 || index >= r->material_count || !r->materials[index].buffer)
    return fail(r, "Invalid SDF map material index.");
  Material *m = &r->materials[index];
  if (!upload_single_channel_map(r, &m->sdf_map, width, height, values, 0)) return 0;
  unsigned mask = (unsigned)m->data[23] | 2u;
  m->data[23] = (float)mask;
  wgpuQueueWriteBuffer(r->queue, m->buffer, 0, m->data, sizeof(m->data));
  bind_material(r, m); r->history = 0;
  return !atomic_load(&r->lifecycle.failed);
}

API int avatar_gpu_normal_map(Renderer *r, int index, int width, int height, const unsigned char *rgba) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (index < 0 || index >= r->material_count || !r->materials[index].buffer)
    return fail(r, "Invalid normal-map material index.");
  if (!rgba || width < 1 || height < 1 || width > 4096 || height > 4096 ||
      width > (int)r->limits.maxTextureDimension2D || height > (int)r->limits.maxTextureDimension2D)
    return fail(r, "Invalid normal map dimensions or data.");
  Material *m = &r->materials[index];
  int levels = 1;
  for (int n = width > height ? width : height; n > 1; n /= 2) levels++;
  size_t count = (size_t)width * height;
  unsigned char *encoded = malloc(count * 4);
  float *vectors = malloc(count * 3 * sizeof(float));
  if (!encoded || !vectors) { free(encoded); free(vectors); return fail(r, "Normal map allocation failed."); }
  for (size_t i = 0; i < count; i++) {
    float nx = (float)rgba[i * 4] / 127.5f - 1.f;
    float ny = (float)rgba[i * 4 + 1] / 127.5f - 1.f;
    float nz = (float)rgba[i * 4 + 2] / 127.5f - 1.f;
    float inv = 1.f / sqrtf(fmaxf(1e-8f, nx * nx + ny * ny + nz * nz));
    vectors[i * 3] = nx * inv; vectors[i * 3 + 1] = ny * inv; vectors[i * 3 + 2] = nz * inv;
  }
  Texture uploaded = texture(r, width, height, levels, WGPUTextureFormat_RGBA8Unorm,
                             WGPUTextureUsage_TextureBinding | WGPUTextureUsage_CopyDst);
  for (int level = 0; level < levels && !atomic_load(&r->lifecycle.failed); level++) {
    size_t cur = (size_t)width * height;
    for (size_t i = 0; i < cur; i++) {
      encoded[i * 4]     = (unsigned char)(fminf(1.f, fmaxf(-1.f, vectors[i * 3])) * 127.5f + 127.5f + 0.5f);
      encoded[i * 4 + 1] = (unsigned char)(fminf(1.f, fmaxf(-1.f, vectors[i * 3 + 1])) * 127.5f + 127.5f + 0.5f);
      encoded[i * 4 + 2] = (unsigned char)(fminf(1.f, fmaxf(-1.f, vectors[i * 3 + 2])) * 127.5f + 127.5f + 0.5f);
      encoded[i * 4 + 3] = 255;
    }
    WGPUTexelCopyTextureInfo dest = WGPU_TEXEL_COPY_TEXTURE_INFO_INIT;
    dest.texture = uploaded.texture; dest.mipLevel = (uint32_t)level;
    WGPUTexelCopyBufferLayout layout = WGPU_TEXEL_COPY_BUFFER_LAYOUT_INIT;
    layout.bytesPerRow = (uint32_t)width * 4; layout.rowsPerImage = (uint32_t)height;
    WGPUExtent3D extent = {(uint32_t)width, (uint32_t)height, 1};
    wgpuQueueWriteTexture(r->queue, &dest, encoded, cur * 4, &layout, &extent);
    int nw = width > 1 ? width / 2 : 1, nh = height > 1 ? height / 2 : 1;
    if (level + 1 < levels) {
      for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) {
        float sx_v = 0.f, sy_v = 0.f, sz_v = 0.f;
        for (int sy = y * height / nh; sy < (y + 1) * height / nh; sy++)
          for (int sx = x * width / nw; sx < (x + 1) * width / nw; sx++) {
            const float *src = vectors + ((size_t)sy * width + sx) * 3;
            sx_v += src[0]; sy_v += src[1]; sz_v += src[2];
          }
        float inv = 1.f / sqrtf(fmaxf(1e-8f, sx_v * sx_v + sy_v * sy_v + sz_v * sz_v));
        float *dst = vectors + ((size_t)y * nw + x) * 3;
        dst[0] = sx_v * inv; dst[1] = sy_v * inv; dst[2] = sz_v * inv;
      }
    }
    width = nw; height = nh;
  }
  free(encoded); free(vectors);
  if (atomic_load(&r->lifecycle.failed)) { free_texture(&uploaded); return 0; }
  free_texture(&m->normal_map); m->normal_map = uploaded;
  unsigned mask = (unsigned)m->data[23] | 1u;
  m->data[23] = (float)mask;
  wgpuQueueWriteBuffer(r->queue, m->buffer, 0, m->data, sizeof(m->data));
  bind_material(r, m); r->history = 0;
  return !atomic_load(&r->lifecycle.failed);
}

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
  float prev_normal_strength = m->data[32];
  float prev_iris_depth = m->data[35];
  memcpy(m->data+28,values,8*sizeof(float));
  m->data[32] = prev_normal_strength;
  m->data[35] = prev_iris_depth;
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  r->history=0;
  return !atomic_load(&r->lifecycle.failed);
}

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

API int avatar_gpu_toon(Renderer *r, int index, const float *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!values || index<0 || index>=r->material_count || !r->materials[index].buffer)
    return fail(r,"Invalid Toon material index or data.");
  for(int i=0;i<8;i++)
    if(!isfinite(values[i]) || values[i]>1.f || values[i]<(i==4?-1.f:0.f))
      return fail(r,"Invalid Toon shade color, weight, shift, or softness.");
  if(values[6]!=0.f || values[7]!=0.f)
    return fail(r,"Toon reserved values must be zero.");
  Material *m=&r->materials[index];
  float prev_sss = m->data[50], prev_hair_shift = m->data[51];
  memcpy(m->data+44,values,8*sizeof(float));
  for(int i=0;i<3;i++) m->data[44+i]=srgb_decode(values[i]);
  m->data[50] = prev_sss;
  m->data[51] = prev_hair_shift;
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  r->history=0;return !atomic_load(&r->lifecycle.failed);
}

/* Anime & Ray-MMD optical extensions (16 floats):
 * 0:normalSmooth, 1:selfShadow, 2:outlineTint, 3:irisDepth,
 * 4:subsurface, 5..7:sssRGB, 8:sheen, 9..11:sheenRGB,
 * 12:hairSpecular, 13:hairShift, 14:normalStrength, 15:roleCode. */
API int avatar_gpu_anime(Renderer *r, int index, const float *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!values || index < 0 || index >= r->material_count || !r->materials[index].buffer)
    return fail(r, "Invalid anime material index or data.");
  for (int i = 0; i < 16; i++)
    if (!isfinite(values[i])) return fail(r, "Anime material parameters must be finite.");
  Material *m = &r->materials[index];
  m->data[5]  = values[15]; /* roleId */
  m->data[6]  = values[0];  /* normalSmooth */
  m->data[7]  = values[1];  /* selfShadow */
  m->data[9]  = values[2];  /* outlineTint */
  m->data[32] = values[14]; /* normalStrength */
  m->data[35] = values[3];  /* irisDepth */
  m->data[50] = values[4];  /* subsurface */
  m->data[51] = values[13]; /* hairShift */
  m->data[52] = srgb_decode(values[5]);
  m->data[53] = srgb_decode(values[6]);
  m->data[54] = srgb_decode(values[7]);
  m->data[55] = values[8];  /* sheen */
  m->data[56] = srgb_decode(values[9]);
  m->data[57] = srgb_decode(values[10]);
  m->data[58] = srgb_decode(values[11]);
  m->data[59] = values[12]; /* hairSpecular */
  wgpuQueueWriteBuffer(r->queue, m->buffer, 0, m->data, sizeof(m->data));
  r->history = 0;
  return !atomic_load(&r->lifecycle.failed);
}

/* Dynamic per-frame Material Morph scale (0..3) and additive delta (4..7). */
API int avatar_gpu_material_morph(Renderer *r, int index, const float *factors) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!factors || index < 0 || index >= r->material_count || !r->materials[index].buffer)
    return fail(r, "Invalid material morph index.");
  for (int i = 0; i < 8; i++)
    if (!isfinite(factors[i])) return fail(r, "Non-finite material morph factor.");
  Material *m = &r->materials[index];
  m->alpha_scale = factors[3];
  m->alpha_add = factors[7];
  memcpy(m->data + 60, factors, 8 * sizeof(float));
  wgpuQueueWriteBuffer(r->queue, m->buffer, 60 * sizeof(float), m->data + 60, 8 * sizeof(float));
  return !atomic_load(&r->lifecycle.failed);
}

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
  m->data[25]=sphere<0?0:(float)mode;
  m->data[26]=toon>=0?1:0;
  m->sphere=sphere; m->toon=toon;
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  bind_material(r,m);
  return !atomic_load(&r->lifecycle.failed);
}

API int avatar_gpu_surface(Renderer *r, int index, const float *surface) {
  if (index < 0 || index >= r->material_count || !r->materials[index].buffer)
    return fail(r, "Invalid surface material index.");
  for (int i=0;i<8;i++)
    if (!isfinite(surface[i]) || surface[i]<0 || surface[i]>(i==2?4.f:1.f) ||
        (i==0 && surface[i]!=0.f && surface[i]!=1.f))
      return fail(r, "Invalid material surface parameters.");
  Material *m=&r->materials[index];
  float prev_tint = m->data[9];
  memcpy(m->data+8,surface,8*sizeof(float));
  m->data[9] = prev_tint;
  m->data[24] = surface[1]; /* seeThrough transmission [0..1] */
  wgpuQueueWriteBuffer(r->queue,m->buffer,0,m->data,sizeof(m->data));
  return !atomic_load(&r->lifecycle.failed);
}

API int avatar_gpu_post(Renderer *r, const float *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!values) {
    memset(r->post, 0, sizeof(r->post));
    r->history = 0;
    return 1;
  }
  for (int i = 0; i < 4; i++)
    if (!isfinite(values[i]) || values[i] < 0.f || values[i] > 4.f)
      return fail(r, "Invalid post-processing parameters.");
  memcpy(r->post, values, sizeof(r->post));
  r->history = 0;
  return 1;
}

static WGPUBindGroup bind_bloom_pass(Renderer *r, WGPUTextureView src, WGPUTextureView base, WGPUBuffer params) {
  WGPUBindGroupEntry entries[4];
  for (int i = 0; i < 4; i++) {
    entries[i] = (WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
    entries[i].binding = (uint32_t)i;
  }
  entries[0].textureView = src;
  entries[1].sampler = r->linear_clamp;
  entries[2].buffer = params;
  entries[2].size = 16;
  entries[3].textureView = base;
  WGPUBindGroupLayout layout = wgpuRenderPipelineGetBindGroupLayout(r->bloom_pipeline, 0);
  WGPUBindGroup group = bind(r, layout, entries, 4);
  DROP(BindGroupLayout, layout);
  return group;
}

/* Bloom: level 0 is half the target; each level halves again while both sides keep at least 8 texels. */
static int prepare_bloom(Renderer *r) {
  int w[BLOOM_LEVELS], h[BLOOM_LEVELS];
  w[0] = r->target_width / 2 > 0 ? r->target_width / 2 : 1;
  h[0] = r->target_height / 2 > 0 ? r->target_height / 2 : 1;
  int levels = 1;
  while (levels < BLOOM_LEVELS && w[levels - 1] / 2 >= 8 && h[levels - 1] / 2 >= 8) {
    w[levels] = w[levels - 1] / 2;
    h[levels] = h[levels - 1] / 2;
    levels++;
  }
  const WGPUTextureUsage usage = WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding;
  for (int i = 0; i < levels; i++) {
    r->bloom_down[i] = texture(r, w[i], h[i], 1, WGPUTextureFormat_RGBA16Float, usage);
    if (i < levels - 1)
      r->bloom_up[i] = texture(r, w[i], h[i], 1, WGPUTextureFormat_RGBA16Float, usage);
  }
  if (atomic_load(&r->lifecycle.failed)) return 0;
  for (int i = 0; i < levels; i++) {
    int sw = i == 0 ? r->target_width : w[i - 1], sh = i == 0 ? r->target_height : h[i - 1];
    WGPUTextureView source = i == 0 ? r->color.view : r->bloom_down[i - 1].view;
    float params[4] = {1.f / (float)sw, 1.f / (float)sh, 0.88f, i == 0 ? 1.f : 0.f};
    wgpuQueueWriteBuffer(r->queue, r->bloom_params[i], 0, params, sizeof(params));
    r->bloom_groups[i] = bind_bloom_pass(r, source, source, r->bloom_params[i]);
  }
  for (int i = levels - 2; i >= 0; i--) {
    int smaller = i + 1;
    WGPUTextureView source = smaller == levels - 1 ? r->bloom_down[smaller].view : r->bloom_up[smaller].view;
    float params[4] = {1.f / (float)w[smaller], 1.f / (float)h[smaller], i == 0 ? 1.f / (float)levels : 1.f, 0.f};
    wgpuQueueWriteBuffer(r->queue, r->bloom_params[BLOOM_LEVELS + i], 0, params, sizeof(params));
    r->bloom_groups[BLOOM_LEVELS + i] =
        bind_bloom_pass(r, source, r->bloom_down[i].view, r->bloom_params[BLOOM_LEVELS + i]);
  }
  r->bloom_levels = levels;
  return !atomic_load(&r->lifecycle.failed);
}

static WGPUTextureView bloom_result(const Renderer *r) {
  return r->bloom_levels > 1 ? r->bloom_up[0].view : r->bloom_down[0].view;
}

static WGPUBindGroup bind_compute(Renderer *r, WGPUComputePipeline pipeline, const uint32_t *bindings,
                                  size_t count, WGPUBuffer destination, size_t destination_bytes, WGPUBuffer params) {
  size_t pixels = (size_t)r->width * r->height, target = (size_t)r->target_width * r->target_height;
  WGPUBindGroupEntry entries[16];
  for (size_t i = 0; i < count; i++) {
    entries[i] = (WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
    entries[i].binding = bindings[i];
    switch (bindings[i]) {
    case 0: entries[i].textureView = r->color.view; break;
    case 1: entries[i].textureView = r->picking.view; break;
    case 2: entries[i].buffer = r->glyphs; entries[i].size = r->glyph_bytes; break;
    case 3: entries[i].buffer = r->options; entries[i].size = sizeof(StageUniform); break;
    case 4: entries[i].buffer = r->cells; entries[i].size = pixels / 128 * 20; break;
    case 5: entries[i].buffer = r->anchors; entries[i].size = pixels * 4; break;
    case 6: entries[i].buffer = destination; entries[i].size = destination_bytes; break;
    case 7: entries[i].textureView = bloom_result(r); break;
    case 8: entries[i].sampler = r->linear_clamp; break;
    case 10: entries[i].textureView = r->geometry.view; break;
    case 11: entries[i].buffer = r->uniform; entries[i].size = 192; break;
    case 12: entries[i].buffer = r->resolved_high; entries[i].size = target * 8; break;
    case 13: entries[i].buffer = params; entries[i].size = 16; break;
    }
  }
  WGPUBindGroupLayout layout = wgpuComputePipelineGetBindGroupLayout(pipeline, 0);
  WGPUBindGroup group = bind(r, layout, entries, count);
  DROP(BindGroupLayout, layout);
  return group;
}

/* Bytes per supersampled target pixel: 28 single-sample, 48 MSAA, at most 6 bloom chain, 8 resolved. */
#define TARGET_BYTES 90u
#define FRAME_BUDGET (512u * 1024u * 1024u)

static size_t staging_bytes(size_t pixels, size_t out_pixels, int output_mode) {
  size_t cell_bytes = pixels / 128 * 20;
  switch (output_mode) {
  case 0: return cell_bytes;
  case 1: return cell_bytes + pixels * 8;
  case 2: return pixels * 8;
  default: return cell_bytes + out_pixels * 8;
  }
}

/* Largest scale up to the request whose targets fit the quality cap, frame budget, and GPU limits. */
static int choose_scale(const Renderer *r, int width, int height, int requested, size_t fixed_bytes) {
  int scale = requested < 1 ? 1 : requested > MAX_SCALE ? MAX_SCALE : requested;
  for (; scale > 1; scale--) {
    size_t tw = (size_t)width * scale, th = (size_t)height * scale, target = tw * th;
    if (target <= QUALITY_PIXELS && target * TARGET_BYTES + fixed_bytes <= FRAME_BUDGET &&
        tw <= r->limits.maxTextureDimension2D && th <= r->limits.maxTextureDimension2D &&
        target * 8 <= r->limits.maxStorageBufferBindingSize)
      break;
  }
  return scale;
}

static int resize(Renderer *r, int width, int height, int requested_scale, int out_width, int out_height,
                  int output_mode) {
  if (width < 8 || height < 16 || width % 8 || height % 16)
    return fail(r, "Frame is not an 8x16 cell grid.");
  if (output_mode != 3) out_width = out_height = 0;
  size_t pixels = (size_t)width * height, out_pixels = (size_t)out_width * out_height,
         cell_bytes = pixels / 128 * 20, bytes = staging_bytes(pixels, out_pixels, output_mode),
         fixed = pixels * 12 + cell_bytes + bytes + out_pixels * 8;
  int scale = choose_scale(r, width, height, requested_scale, fixed);
  if (width == r->width && height == r->height && scale == r->scale && out_width == r->out_width &&
      out_height == r->out_height && output_mode == r->output_mode && r->staging_size == bytes &&
      r->adaptive_group)
    return 1;
  size_t target = pixels * scale * scale;
  if (target * TARGET_BYTES + fixed > FRAME_BUDGET)
    return fail(r, "Avatar frame targets exceed the 512 MiB budget.");
  if (width * scale > (int)r->limits.maxTextureDimension2D ||
      height * scale > (int)r->limits.maxTextureDimension2D ||
      target * 8 > r->limits.maxStorageBufferBindingSize ||
      out_pixels * 8 > r->limits.maxStorageBufferBindingSize ||
      bytes > r->limits.maxBufferSize)
    return fail(r, "Frame exceeds GPU limits.");
  clear_targets(r);
  r->width = width;
  r->height = height;
  r->scale = scale;
  r->target_width = width * scale;
  r->target_height = height * scale;
  r->out_width = out_width;
  r->out_height = out_height;
  int tw = r->target_width, th = r->target_height;
  r->color = texture(r, tw, th, 1, WGPUTextureFormat_RGBA16Float,
                     WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding);
  r->picking = texture(r, tw, th, 1, WGPUTextureFormat_RGBA16Uint,
                       WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding);
  r->depth = texture(r, tw, th, 1, WGPUTextureFormat_Depth32Float, WGPUTextureUsage_RenderAttachment);
  r->geometry = texture(r, tw, th, 1, WGPUTextureFormat_RGBA16Float,
                        WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding);
  r->color_msaa = texture_samples(r, tw, th, 1, WGPUTextureFormat_RGBA16Float, WGPUTextureUsage_RenderAttachment, 4);
  r->depth_msaa = texture_samples(r, tw, th, 1, WGPUTextureFormat_Depth32Float, WGPUTextureUsage_RenderAttachment, 4);
  r->cells = buffer(r, cell_bytes, WGPUBufferUsage_Storage | WGPUBufferUsage_CopySrc, NULL);
  r->anchors = buffer(r, pixels * 4, WGPUBufferUsage_Storage, NULL);
  r->resolved = buffer(r, pixels * 8, WGPUBufferUsage_Storage | WGPUBufferUsage_CopySrc, NULL);
  r->resolved_high = buffer(r, target * 8, WGPUBufferUsage_Storage, NULL);
  if (out_pixels)
    r->graphics = buffer(r, out_pixels * 8, WGPUBufferUsage_Storage | WGPUBufferUsage_CopySrc, NULL);
  r->staging = buffer(r, bytes, WGPUBufferUsage_CopyDst | WGPUBufferUsage_MapRead, NULL);
  r->staging_size = bytes;
  r->output_mode = output_mode;
  if (atomic_load(&r->lifecycle.failed) || !prepare_bloom(r)) return 0;
  uint32_t sample_params[4] = {(uint32_t)width, (uint32_t)height, (uint32_t)tw, (uint32_t)th};
  wgpuQueueWriteBuffer(r->queue, r->sample_params, 0, sample_params, sizeof(sample_params));
  r->adaptive_group = bind_compute(r, r->adaptive, fit_bindings, FIT_BINDINGS, r->resolved, pixels * 8, NULL);
  r->resolve_group = bind_compute(r, r->resolve, resolve_bindings, RESOLVE_BINDINGS, r->resolved, pixels * 8,
                                  r->sample_params);
  if (out_pixels) {
    uint32_t graphics_params[4] = {(uint32_t)out_width, (uint32_t)out_height, (uint32_t)tw, (uint32_t)th};
    wgpuQueueWriteBuffer(r->queue, r->graphics_params, 0, graphics_params, sizeof(graphics_params));
    r->graphics_group = bind_compute(r, r->resolve, resolve_bindings, RESOLVE_BINDINGS, r->graphics,
                                     out_pixels * 8, r->graphics_params);
  }
  return !atomic_load(&r->lifecycle.failed);
}

API int avatar_gpu_lighting(Renderer *r, const float *values) {
  if (atomic_load(&r->lifecycle.failed)) return 0;
  if (!values) return fail(r, "Missing studio lighting parameters.");
  for (int i = 0; i < 16; i++)
    if (!isfinite(values[i]) || fabsf(values[i]) > 100000.f)
      return fail(r, "Studio lighting requires finite bounded values.");
  float length = sqrtf(values[0]*values[0]+values[1]*values[1]+values[2]*values[2]);
  if (length < 0.0001f || values[11] < 0.01f ||
      values[3] < 0 || values[3] > 8 || values[4] < 0 || values[4] > 4 ||
      values[5] < 0 || values[5] > 2 || values[6] < 0 || values[6] > 1 ||
      values[7] <= 0 || values[7] > 8 || values[12] < 0 || values[12] > 4 ||
      values[13] < 0 || values[13] > 0.35f ||
      values[14] != 0.f || values[15] != 0.f)
    return fail(r, "Invalid studio direction, intensity, shadow amount, exposure, or volume.");
  memcpy(r->lighting, values, sizeof(r->lighting));
  for (int i = 0; i < 3; i++) r->lighting[i] /= length;
  r->history = 0;
  ShadowMode mode = values[6] == 0.f ? ShadowOff : ShadowSoft;
  if (!prepare_shadow(r, mode)) return 0;
  bind_lighting(r);
  if (values[12] > 0.f && !prepare_environment(r)) return 0;
  return 1;
}

static void material_alpha_bounds(const Renderer *r, const Material *m, float *out_lo, float *out_hi) {
  const Texture *t = &r->textures[m->texture < 0 ? r->texture_count : m->texture];
  float a0 = fminf(1.f, fmaxf(0.f, t->alpha_min * m->alpha_scale + m->alpha_add));
  float a1 = fminf(1.f, fmaxf(0.f, t->alpha_max * m->alpha_scale + m->alpha_add));
  *out_lo = fminf(a0, a1);
  *out_hi = fmaxf(a0, a1);
}

static int material_visible(Renderer *r, Material *m, float minimum, float maximum) {
  if (m->count <= 0) return 0;
  float lo, hi;
  material_alpha_bounds(r, m, &lo, &hi);
  return hi >= minimum - 0.00001f && lo <= maximum + 0.00001f;
}

/* Compute texel-snapped adaptive shadow sphere for portrait/close-up framing. */
static void compute_shadow_volume(const Renderer *r, const float *p, float out_volume[4]) {
  float cx = r->lighting[8], cy = r->lighting[9], cz = r->lighting[10];
  float radius = r->lighting[11];
  float scale = p[12];
  if (scale > 0.f && scale < 0.99f) {
    cx = p[0]; cy = p[1]; cz = p[2];
    radius = fmaxf(0.01f, radius * scale);
  }
  float lx = r->lighting[0], ly = r->lighting[1], lz = r->lighting[2];
  float upx = 0.f, upy = fabsf(ly) > 0.95f ? 0.f : 1.f, upz = fabsf(ly) > 0.95f ? 1.f : 0.f;
  /* right = normalize(cross(up, -L)) */
  float rx = upy * (-lz) - upz * (-ly);
  float ry = upz * (-lx) - upx * (-lz);
  float rz = upx * (-ly) - upy * (-lx);
  float rinv = 1.f / sqrtf(fmaxf(1e-12f, rx * rx + ry * ry + rz * rz));
  rx *= rinv; ry *= rinv; rz *= rinv;
  /* vertical = cross(-L, right) */
  float vx = (-ly) * rz - (-lz) * ry;
  float vy = (-lz) * rx - (-lx) * rz;
  float vz = (-lx) * ry - (-ly) * rx;

  float texel = (2.f * radius) / (float)shadow_size(r);
  float u = cx * rx + cy * ry + cz * rz;
  float v = cx * vx + cy * vy + cz * vz;
  float w = cx * (-lx) + cy * (-ly) + cz * (-lz);
  u = floorf(u / texel + 0.5f) * texel;
  v = floorf(v / texel + 0.5f) * texel;
  out_volume[0] = rx * u + vx * v + (-lx) * w;
  out_volume[1] = ry * u + vy * v + (-ly) * w;
  out_volume[2] = rz * u + vz * v + (-lz) * w;
  out_volume[3] = radius;
}

static int submit(Renderer *r, int grid_width, int grid_height, int requested_scale, int out_width,
                  int out_height, const float *p, int output_mode) {
  if (r->readback) return fail(r, "A readback is already pending.");
  if (r->software_adapter && output_mode <= 1) requested_scale = 1;
  if (!p) return fail(r, "Missing frame parameters.");
  if (atomic_load(&r->lifecycle.failed) ||
      !resize(r, grid_width, grid_height, requested_scale, out_width, out_height, output_mode))
    return 0;
  /* Scene passes run on the supersampled target; downsampling restores the 8x16 grid. */
  int width = r->target_width, height = r->target_height;
  float frame[48] = {0};
  frame[0] = p[0]; frame[1] = p[1]; frame[2] = p[2];
  frame[4] = cosf(p[4]); frame[5] = sinf(p[4]);
  frame[6] = cosf(p[5]); frame[7] = sinf(p[5]);
  frame[8] = p[3];
  frame[9] = 3.14f * (float)height / ((float)width * p[6]);
  frame[10] = p[10];
  frame[11] = p[11]; /* modelHeight */
  frame[12] = (float)width; frame[13] = (float)height;
  frame[14] = p[6]; frame[15] = p[9];
  /* The floor-shadow anchor arrives in grid pixels; targets are supersampled. */
  frame[16] = p[7] * (float)r->scale; frame[17] = p[8] * (float)r->scale; frame[18] = 0.f;
  memcpy(frame + 20, r->lighting, 8 * sizeof(float));
  compute_shadow_volume(r, p, frame + 28);
  frame[32] = 1.f;
  frame[33] = r->lighting[12];
  frame[34] = r->lighting[13];
  frame[35] = 0.f;
  memcpy(frame + 36, p + 13, 4 * sizeof(float)); /* headWorldPos + headRadius */
  frame[40] = p[17]; frame[41] = p[18]; frame[42] = p[19]; /* headForward */
  memcpy(frame + 44, r->post, 4 * sizeof(float));
  StageUniform options = {(uint32_t)grid_width / 8, (uint32_t)grid_height / 16,
                         (uint32_t)!r->history, r->mode, r->color_mode, r->backdrop_rgb,
                         r->foreground_rgb, (uint32_t)r->software_adapter};
  if (!r->skinning_group || !r->pose_ready)
    return fail(r,"A complete pose is required before rendering.");
  wgpuQueueWriteBuffer(r->queue, r->uniform, 0, frame, sizeof(frame));
  wgpuQueueWriteBuffer(r->queue, r->options, 0, &options, sizeof(options));
  int bloom_active = r->post[1] > 0.f;

  if (r->tex_encoded || r->tex_linear) {
    free(r->tex_encoded); r->tex_encoded = NULL; r->tex_encoded_cap = 0;
    free(r->tex_linear); r->tex_linear = NULL; r->tex_linear_cap = 0;
  }
  WGPUCommandEncoder encoder = wgpuDeviceCreateCommandEncoder(r->device, NULL);
  {
    WGPUComputePassEncoder skin = wgpuCommandEncoderBeginComputePass(encoder, NULL);
    wgpuComputePassEncoderSetPipeline(skin, r->skinning);
    wgpuComputePassEncoderSetBindGroup(skin, 0, r->skinning_group, 0, NULL);
    wgpuComputePassEncoderDispatchWorkgroups(skin, (uint32_t)((r->vertex_count + 63) / 64), 1, 1);
    wgpuComputePassEncoderEnd(skin); DROP(ComputePassEncoder, skin);
  }
  if (r->shadow_mode == ShadowSoft) {
    WGPURenderPassDepthStencilAttachment shadow_depth = WGPU_RENDER_PASS_DEPTH_STENCIL_ATTACHMENT_INIT;
    shadow_depth.view = r->shadow.view;
    shadow_depth.depthLoadOp = WGPULoadOp_Clear;
    shadow_depth.depthStoreOp = WGPUStoreOp_Store;
    shadow_depth.depthClearValue = 1;
    WGPURenderPassColorAttachment raw_depth = WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT;
    raw_depth.view = r->shadow_depth_color.view;
    raw_depth.loadOp = WGPULoadOp_Clear;
    raw_depth.storeOp = WGPUStoreOp_Store;
    raw_depth.clearValue = (WGPUColor){1, 1, 1, 1};
    WGPURenderPassDescriptor shadow_pass = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
    shadow_pass.depthStencilAttachment = &shadow_depth;
    shadow_pass.colorAttachmentCount = 1;
    shadow_pass.colorAttachments = &raw_depth;
    WGPURenderPassEncoder shadow_draw = wgpuCommandEncoderBeginRenderPass(encoder, &shadow_pass);
    wgpuRenderPassEncoderSetBindGroup(shadow_draw, 0, r->scene_group, 0, NULL);
    wgpuRenderPassEncoderSetVertexBuffer(shadow_draw, 0, r->vertices, 0, (size_t)r->vertex_count * VERTEX_STRIDE);
    wgpuRenderPassEncoderSetIndexBuffer(shadow_draw, r->indices, WGPUIndexFormat_Uint32, 0, (size_t)r->index_count * 4);
    WGPURenderPipeline cur_pipe = NULL;
    int group1_bound = 0;
    for (int i = 0; i < r->material_count; i++) {
      Material *m = &r->materials[i];
      if (m->count <= 0 || !m->group) continue;
      float lo, hi;
      material_alpha_bounds(r, m, &lo, &hi);
      if (hi < 0.5f - 0.00001f) continue;
      int single_sided = (m->data[8] == 0.f);
      int opaque = (lo >= 0.5f);
      WGPURenderPipeline want =
          opaque ? (single_sided ? r->shadow_opaque_cull : r->shadow_opaque)
                 : (single_sided ? r->shadow_cutout_cull : r->shadow_pipeline);
      if (want != cur_pipe) {
        wgpuRenderPassEncoderSetPipeline(shadow_draw, want);
        cur_pipe = want;
      }
      if (!opaque || !group1_bound) {
        wgpuRenderPassEncoderSetBindGroup(shadow_draw, 1, m->group, 0, NULL);
        group1_bound = 1;
      }
      wgpuRenderPassEncoderDrawIndexed(shadow_draw, (uint32_t)m->count, 1, (uint32_t)m->first, 0, 0);
    }
    wgpuRenderPassEncoderEnd(shadow_draw);
    DROP(RenderPassEncoder, shadow_draw);
  }

  // Unified 4x MSAA Opaque + Inverted-Hull Outline + Two-Pass Ordered Premultiplied Alpha Pass resolved directly to r->color.
  {
    WGPURenderPassColorAttachment color_att = WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT;
    color_att.view = r->color_msaa.view;
    color_att.resolveTarget = r->color.view;
    color_att.loadOp = WGPULoadOp_Clear;
    color_att.storeOp = WGPUStoreOp_Store;
    color_att.clearValue = (WGPUColor){0, 0, 0, 0};
    WGPURenderPassDepthStencilAttachment depth = WGPU_RENDER_PASS_DEPTH_STENCIL_ATTACHMENT_INIT;
    depth.view = r->depth_msaa.view;
    depth.depthLoadOp = WGPULoadOp_Clear;
    depth.depthStoreOp = WGPUStoreOp_Store;
    depth.depthClearValue = 1;
    WGPURenderPassDescriptor pass = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
    pass.colorAttachmentCount = 1;
    pass.colorAttachments = &color_att;
    pass.depthStencilAttachment = &depth;
    WGPURenderPassEncoder draw = wgpuCommandEncoderBeginRenderPass(encoder, &pass);
    wgpuRenderPassEncoderSetBindGroup(draw, 0, r->scene_group, 0, NULL);
    wgpuRenderPassEncoderSetBindGroup(draw, 2, r->shadow_group, 0, NULL);
    wgpuRenderPassEncoderSetVertexBuffer(draw, 0, r->vertices, 0, (size_t)r->vertex_count * VERTEX_STRIDE);
    wgpuRenderPassEncoderSetIndexBuffer(draw, r->indices, WGPUIndexFormat_Uint32, 0, (size_t)r->index_count * 4);
    WGPURenderPipeline cur_pipe = NULL;
    for (int i = 0; i < r->material_count; i++) {
      Material *m = &r->materials[i];
      if (m->count <= 0) continue;
      float lo, hi;
      material_alpha_bounds(r, m, &lo, &hi);
      if (hi < 0.995f - 0.00001f) continue;
      int single_sided = (m->data[8] == 0.f);
      int opaque = (lo >= 0.995f);
      WGPURenderPipeline want =
          opaque ? (single_sided ? r->scene_opaque_cull : r->scene_opaque)
                 : (single_sided ? r->scene_cutout_cull : r->scene);
      if (want != cur_pipe) {
        wgpuRenderPassEncoderSetPipeline(draw, want);
        cur_pipe = want;
      }
      wgpuRenderPassEncoderSetBindGroup(draw, 1, m->group, 0, NULL);
      wgpuRenderPassEncoderDrawIndexed(draw, (uint32_t)m->count, 1, (uint32_t)m->first, 0, 0);
    }
    {
      for (int i = 0; i < r->material_count; i++) {
        Material *m = &r->materials[i];
        if (m->data[10] <= 0.f || m->data[11] <= 0.f) continue;
        if (!material_visible(r, m, 0.995f, INFINITY)) continue;
        if (cur_pipe != r->outline) {
          wgpuRenderPassEncoderSetPipeline(draw, r->outline);
          cur_pipe = r->outline;
        }
        wgpuRenderPassEncoderSetBindGroup(draw, 1, m->group, 0, NULL);
        wgpuRenderPassEncoderDrawIndexed(draw, (uint32_t)m->count, 1, (uint32_t)m->first, 0, 0);
      }
    }
    // Ordered translucent pass in authored PMX material order (backfaces then frontfaces per double-sided material).
    for (int i = 0; i < r->material_count; i++) {
      Material *m = &r->materials[i];
      if (!material_visible(r, m, 0.00392f, 0.995f)) continue;
      wgpuRenderPassEncoderSetBindGroup(draw, 1, m->group, 0, NULL);
      if (m->data[8] != 0.f) {
        if (cur_pipe != r->translucent_back) {
          wgpuRenderPassEncoderSetPipeline(draw, r->translucent_back);
          cur_pipe = r->translucent_back;
        }
        wgpuRenderPassEncoderDrawIndexed(draw, (uint32_t)m->count, 1, (uint32_t)m->first, 0, 0);
      }
      if (cur_pipe != r->translucent) {
        wgpuRenderPassEncoderSetPipeline(draw, r->translucent);
        cur_pipe = r->translucent;
      }
      wgpuRenderPassEncoderDrawIndexed(draw, (uint32_t)m->count, 1, (uint32_t)m->first, 0, 0);
    }
    // Anime see-through bangs pass: occluded front-facing eyebrows/eyelashes transmit softly through hair.
    for (int i = 0; i < r->material_count; i++) {
      Material *m = &r->materials[i];
      if (m->data[24] <= 0.f) continue;
      if (!material_visible(r, m, 0.05f, INFINITY)) continue;
      if (cur_pipe != r->brow_bleed) {
        wgpuRenderPassEncoderSetPipeline(draw, r->brow_bleed);
        cur_pipe = r->brow_bleed;
      }
      wgpuRenderPassEncoderSetBindGroup(draw, 1, m->group, 0, NULL);
      wgpuRenderPassEncoderDrawIndexed(draw, (uint32_t)m->count, 1, (uint32_t)m->first, 0, 0);
    }
    wgpuRenderPassEncoderEnd(draw);
    DROP(RenderPassEncoder, draw);
  }

  // Single-sample Picking + Reciprocal Depth + Unlit Albedo Pass.
  {
    WGPURenderPassColorAttachment attachments[2] = {
        WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT, WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT};
    attachments[0].view = r->geometry.view;
    attachments[0].loadOp = WGPULoadOp_Clear;
    attachments[0].storeOp = WGPUStoreOp_Store;
    attachments[0].clearValue = (WGPUColor){0, 0, 0, 0};
    attachments[1].view = r->picking.view;
    attachments[1].loadOp = WGPULoadOp_Clear;
    attachments[1].storeOp = WGPUStoreOp_Store;
    attachments[1].clearValue = (WGPUColor){0, 0, 0, 0};
    WGPURenderPassDepthStencilAttachment depth = WGPU_RENDER_PASS_DEPTH_STENCIL_ATTACHMENT_INIT;
    depth.view = r->depth.view;
    depth.depthLoadOp = WGPULoadOp_Clear;
    depth.depthStoreOp = WGPUStoreOp_Store;
    depth.depthClearValue = 1;
    WGPURenderPassDescriptor pass = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
    pass.colorAttachmentCount = 2;
    pass.colorAttachments = attachments;
    pass.depthStencilAttachment = &depth;
    WGPURenderPassEncoder draw = wgpuCommandEncoderBeginRenderPass(encoder, &pass);
    wgpuRenderPassEncoderSetBindGroup(draw, 0, r->scene_group, 0, NULL);
    wgpuRenderPassEncoderSetBindGroup(draw, 2, r->shadow_group, 0, NULL);
    wgpuRenderPassEncoderSetVertexBuffer(draw, 0, r->vertices, 0, (size_t)r->vertex_count * VERTEX_STRIDE);
    wgpuRenderPassEncoderSetIndexBuffer(draw, r->indices, WGPUIndexFormat_Uint32, 0, (size_t)r->index_count * 4);
    WGPURenderPipeline cur_pipe = NULL;
    for (int i = 0; i < r->material_count; i++) {
      Material *m = &r->materials[i];
      if (m->count <= 0) continue;
      float lo, hi;
      material_alpha_bounds(r, m, &lo, &hi);
      if (hi < 0.15f - 0.00001f) continue;
      int single_sided = (m->data[8] == 0.f);
      int opaque = (lo > 0.1501f);
      WGPURenderPipeline want =
          opaque ? (single_sided ? r->picking_opaque_cull : r->picking_opaque)
                 : (single_sided ? r->picking_cutout_cull : r->transparent_pick);
      if (want != cur_pipe) {
        wgpuRenderPassEncoderSetPipeline(draw, want);
        cur_pipe = want;
      }
      wgpuRenderPassEncoderSetBindGroup(draw, 1, m->group, 0, NULL);
      wgpuRenderPassEncoderDrawIndexed(draw, (uint32_t)m->count, 1, (uint32_t)m->first, 0, 0);
    }
    wgpuRenderPassEncoderEnd(draw);
    DROP(RenderPassEncoder, draw);
  }

  // Optional HDR bloom: downsample chain from the scene, then accumulate back up to half resolution.
  if (bloom_active) {
    for (int pass = 0; pass < 2 * r->bloom_levels - 1; pass++) {
      int down = pass < r->bloom_levels;
      int level = down ? pass : 2 * r->bloom_levels - 2 - pass;
      WGPURenderPassColorAttachment att = WGPU_RENDER_PASS_COLOR_ATTACHMENT_INIT;
      att.view = down ? r->bloom_down[level].view : r->bloom_up[level].view;
      att.loadOp = WGPULoadOp_Clear;
      att.storeOp = WGPUStoreOp_Store;
      WGPURenderPassDescriptor pass_desc = WGPU_RENDER_PASS_DESCRIPTOR_INIT;
      pass_desc.colorAttachmentCount = 1;
      pass_desc.colorAttachments = &att;
      WGPURenderPassEncoder draw = wgpuCommandEncoderBeginRenderPass(encoder, &pass_desc);
      wgpuRenderPassEncoderSetPipeline(draw, down ? r->bloom_pipeline : r->bloom_up_pipeline);
      wgpuRenderPassEncoderSetBindGroup(draw, 0, r->bloom_groups[down ? level : BLOOM_LEVELS + level], 0, NULL);
      wgpuRenderPassEncoderDraw(draw, 3, 1, 0, 0);
      wgpuRenderPassEncoderEnd(draw);
      DROP(RenderPassEncoder, draw);
    }
  }

  {
    WGPUComputePassEncoder resolve_pass = wgpuCommandEncoderBeginComputePass(encoder, NULL);
    wgpuComputePassEncoderSetPipeline(resolve_pass, r->resolve);
    wgpuComputePassEncoderSetBindGroup(resolve_pass, 0, r->resolve_group, 0, NULL);
    wgpuComputePassEncoderDispatchWorkgroups(resolve_pass, (uint32_t)(width / 8), (uint32_t)(height / 8), 1);
    wgpuComputePassEncoderEnd(resolve_pass);
    DROP(ComputePassEncoder, resolve_pass);
  }
  // Separate compute passes enforce strict storage-buffer memory barriers on GL backends.
  {
    WGPUComputePassEncoder sample_pass = wgpuCommandEncoderBeginComputePass(encoder, NULL);
    wgpuComputePassEncoderSetPipeline(sample_pass, r->downsample);
    wgpuComputePassEncoderSetBindGroup(sample_pass, 0, r->resolve_group, 0, NULL);
    wgpuComputePassEncoderDispatchWorkgroups(sample_pass, (uint32_t)(grid_width / 8), (uint32_t)(grid_height / 8), 1);
    if (r->graphics_group) {
      wgpuComputePassEncoderSetBindGroup(sample_pass, 0, r->graphics_group, 0, NULL);
      wgpuComputePassEncoderDispatchWorkgroups(sample_pass, (uint32_t)((r->out_width + 7) / 8),
                                               (uint32_t)((r->out_height + 7) / 8), 1);
    }
    wgpuComputePassEncoderEnd(sample_pass);
    DROP(ComputePassEncoder, sample_pass);
  }
  size_t cell_bytes = (size_t)grid_width * grid_height / 128 * 20;
  if (output_mode != 2) {
    WGPUComputePassEncoder fit_pass = wgpuCommandEncoderBeginComputePass(encoder, NULL);
    wgpuComputePassEncoderSetPipeline(fit_pass, r->adaptive);
    wgpuComputePassEncoderSetBindGroup(fit_pass, 0, r->adaptive_group, 0, NULL);
    wgpuComputePassEncoderDispatchWorkgroups(fit_pass, (uint32_t)(grid_width / 8), (uint32_t)(grid_height / 16), 1);
    wgpuComputePassEncoderEnd(fit_pass);
    DROP(ComputePassEncoder, fit_pass);
    wgpuCommandEncoderCopyBufferToBuffer(encoder, r->cells, 0, r->staging, 0, cell_bytes);
  }
  if (output_mode == 1 || output_mode == 2)
    wgpuCommandEncoderCopyBufferToBuffer(encoder, r->resolved, 0, r->staging,
        output_mode == 2 ? 0 : cell_bytes, (size_t)grid_width * grid_height * 8);
  if (output_mode == 3)
    wgpuCommandEncoderCopyBufferToBuffer(encoder, r->graphics, 0, r->staging, cell_bytes,
        (size_t)r->out_width * r->out_height * 8);
  WGPUCommandBuffer commands = wgpuCommandEncoderFinish(encoder, NULL);
  wgpuQueueSubmit(r->queue, 1, &commands);
  DROP(CommandBuffer, commands);
  DROP(CommandEncoder, encoder);
  if (atomic_load(&r->lifecycle.failed))
    return 0;
  r->readback = map_readback(r, r->staging, r->staging_size);
  return r->readback != NULL && !atomic_load(&r->lifecycle.failed);
}

API int avatar_gpu_poll_cells(Renderer *r) {
  if (!r->readback) { fail(r, "No readback is pending."); return -1; }
  return poll_readback(r, r->readback);
}

API int avatar_gpu_wait_cells(Renderer *r) {
  int state=avatar_gpu_poll_cells(r);
  if(state!=0) return state;
  double deadline=monotonic_seconds()+0.002;
  unsigned delay_us=25;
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
    if(delay_us<200) delay_us*=2;
  }
  return state;
}

static int collect(Renderer *r, uint32_t *out, size_t bytes,
                   uint32_t *samples, size_t sample_bytes) {
  size_t cell_bytes = r->output_mode == 2 ? 0 : (size_t)r->width * r->height / 128 * 20;
  size_t required_samples = r->output_mode == 3 ? (size_t)r->out_width * r->out_height * 8 :
                            r->output_mode ? (size_t)r->width * r->height * 8 : 0;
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
  if (r->output_mode != 1 && r->output_mode != 3)
    return fail(r, "No diagnostic capture or graphics frame was submitted.");
  return collect(r, out, bytes, samples, sample_bytes);
}

API int avatar_gpu_submit_cells(Renderer *r, const float *vertices, int columns,
                                int rows, const float *p) {
  if (columns < 1 || rows < 1 || columns > 1024 || rows > 1024)
    return fail(r, "Invalid terminal grid dimensions.");
  if (vertices) return fail(r, "CPU vertex uploads are unsupported.");
  return submit(r, columns * 8, rows * 16, 2, 0, 0, p, 0);
}

API int avatar_gpu_submit_capture(Renderer *r, int columns, int rows, const float *p) {
  if (columns < 1 || rows < 1 || columns > 1024 || rows > 1024 ||
      (size_t)columns * rows > 262144)
    return fail(r, "Invalid diagnostic grid dimensions.");
  return submit(r, columns * 8, rows * 16, 2, 0, 0, p, 1);
}

/* Graphics frames return fitted cells for hit-testing plus pixels area-filtered to width x height. */
API int avatar_gpu_submit_graphics(Renderer *r, int columns, int rows, int width, int height, const float *p) {
  if (columns < 1 || rows < 1 || columns > 1024 || rows > 1024 ||
      (size_t)columns * rows > 262144)
    return fail(r, "Invalid graphics grid dimensions.");
  if (width < 1 || height < 1 || width > 8192 || height > 8192 || (size_t)width * height > 8388608)
    return fail(r, "Invalid graphics output dimensions.");
  int scale_x = (width + columns * 8 - 1) / (columns * 8), scale_y = (height + rows * 16 - 1) / (rows * 16);
  int scale = scale_x > scale_y ? scale_x : scale_y;
  return submit(r, columns * 8, rows * 16, scale < 2 ? 2 : scale, width, height, p, 3);
}

API int avatar_gpu_submit_pixels(Renderer *r, int width, int height, const float *p) {
  if (width < 8 || height < 16 || width > 8192 || height > 8192)
    return fail(r, "Invalid pixel viewport dimensions.");
  return submit(r, width, height, 2, 0, 0, p, 2);
}

API int avatar_gpu_collect_pixels(Renderer *r, uint32_t *samples, size_t bytes) {
  if (r->output_mode != 2) return fail(r, "No pixel frame was submitted.");
  return collect(r, NULL, 0, samples, bytes);
}
