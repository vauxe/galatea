/* Optional hardware qualification. Includes the bridge to use its real loader,
 * shader, adapter selection, and bounded readback without a production test API. */
#include "../../src/Galatea.App/Avatar/Native/wgpu-renderer.c"

#include "check-assets.h"

static const char *probe =
"\n@compute @workgroup_size(128) fn checkGlyph(@builtin(workgroup_id) group:vec3<u32>,@builtin(local_invocation_index) lane:u32) {\n"
" let word=source[lane].x;\n"
" samples[lane]=linear_to_lab(srgb_to_linear(source_rgb(word)));\n"
" picks[lane]=vec2(word>>24u,0u);\n"
" workgroupBarrier();\n"
" if group.x==glyphCount() {\n"
"   if lane==0u {\n"
"     historyCodepoint=source[0].y;\n"
"     historyAllowed=select(0u,1u,historyCodepoint!=0u);\n"
"     let fit=fit_braille(vec2(source[1].y,0u));\n"
"     cells[group.x]=Cell(fit.mask,fit.foreground,fit.background,0u,0u);\n"
"   }\n"
"   return;\n"
" }\n"
" build_integral(lane);\n"
" if lane==0u {\n"
"   let fit=evaluate(group.x);\n"
"   cells[group.x]=Cell(group.x,fit.foreground,fit.background,bitcast<u32>(fit.error),bitcast<u32>(residual(fit)));\n"
" }\n"
"}\n";

typedef struct { double v[3]; } Color;

typedef struct {
  const char *name;
  const uint8_t *counts;
  uint32_t surface,detail,detail_subcells,detail_pixels,detail_material,cell_x,previous;
  uint32_t mask,foreground;
} BrailleFixture;

static const uint8_t empty[8]={0};
static const uint8_t half[8]={16,16,16,16,0,0,0,0};
static const uint8_t full[8]={16,16,16,16,16,16,16,16};
static const uint8_t near_full[8]={8,16,16,16,16,16,16,16};
static const uint8_t tiny[8]={0,0,0,2,0,0,0,0};
static const uint8_t tiny_spot[8]={1,0,0,2,0,0,0,0};
static const uint8_t fringe[8]={4,0,0,0,16,16,16,16};
static const uint32_t stage=0x121216;
static const BrailleFixture braille_fixtures[]={
  {"empty stage",                 empty,     0x000000, 0x000000, 0x00,  0, 0, 0, 0x0000, 0x00, 0x121216},
  {"silhouette",                  half,      0xaaaaaa, 0x000000, 0x00,  0, 0, 0, 0x0000, 0x07, 0xacacac},
  {"neighbor Bayer phase",        half,      0xaaaaaa, 0x000000, 0x00,  0, 0, 1, 0x0000, 0x05, 0xacacac},
  {"flat interior",               full,      0xd8ab92, 0x000000, 0x00,  0, 0, 0, 0x0000, 0xbf, 0xdbac92},
  {"near-full interior",          near_full, 0xd8ab92, 0x000000, 0x00,  0, 0, 0, 0x0000, 0xbf, 0xdbac92},
  {"black after highlights",      full,      0x000000, 0x000000, 0x00,  0, 0, 0, 0x28ff, 0x00, 0x121216},
  {"deep shadow stipple",         full,      0x202020, 0x000000, 0x00,  0, 0, 0, 0x0000, 0x01, 0x2c2c2c},
  {"midtones",                    full,      0x808080, 0x000000, 0x00,  0, 0, 0, 0x0000, 0x9d, 0x848484},
  {"light surface",               full,      0xd7d7d7, 0x000000, 0x00,  0, 0, 0, 0x0000, 0xbf, 0xd7d7d7},
  {"specular density",            full,      0xffffff, 0x000000, 0x00,  0, 0, 0, 0x28bf, 0xff, 0xffffff},
  {"local catchlight",            full,      0x232323, 0xf0f0f0, 0x08, 16, 0, 0, 0x0000, 0x40, 0xf0f0f0},
  {"dark chroma lift",            full,      0x402f80, 0x000000, 0x00,  0, 0, 0, 0x0000, 0x05, 0x493691},
  {"chroma-weighted dots",        full,      0x924253, 0x507b82, 0xaa, 16, 0, 0, 0x0000, 0x95, 0x84646e},
  {"thin silhouette",             tiny,      0x402f80, 0x000000, 0x00,  0, 0, 0, 0x0000, 0x40, 0x493691},
  {"hair tip survives a speck",   tiny_spot, 0x241648, 0xffffff, 0x01,  1, 0, 0, 0x0000, 0x40, 0x30215b},
  {"fringe clears with history",  fringe,    0xffffff, 0x000000, 0x00,  0, 0, 0, 0x28ff, 0xb8, 0xffffff},
  {"same-material dark contour",  full,      0xbebebe, 0x202020, 0x01,  8, 0, 0, 0x0000, 0xbe, 0xbfbfbf},
  {"same-material thin shading",  full,      0xd2d2d2, 0x3c3c3c, 0x10,  4, 0, 0, 0x0000, 0xbf, 0xcdcdcd},
  {"mixed-material thin contour", full,      0xd2d2d2, 0x3c3c3c, 0x10,  4, 2, 0, 0x0000, 0xb7, 0xd3d3d3},
  {"fall without history",        half,      0xa2a2a2, 0x000000, 0x00,  0, 0, 0, 0x0000, 0x05, 0xa4a4a4},
  {"fall inside deadband",        half,      0xa2a2a2, 0x000000, 0x00,  0, 0, 0, 0x2807, 0x07, 0xa4a4a4},
  {"rise without history",        half,      0xaaaaaa, 0x000000, 0x00,  0, 0, 0, 0x0000, 0x07, 0xacacac},
  {"rise inside deadband",        half,      0xaaaaaa, 0x000000, 0x00,  0, 0, 0, 0x2805, 0x05, 0xacacac},
  {"fall past deadband",          half,      0x969696, 0x000000, 0x00,  0, 0, 0, 0x2807, 0x05, 0x999999},
  {"rise past deadband",          half,      0xb5b5b5, 0x000000, 0x00,  0, 0, 0, 0x2805, 0x07, 0xb6b6b6},
  {"disocclusion clears dots",    empty,     0x000000, 0x000000, 0x00,  0, 0, 0, 0x28ff, 0x00, 0x121216},
};

static Color to_lab(uint32_t rgb) {
  double linear[3];
  for(unsigned i=0;i<3;i++) {
    double v=((rgb>>(16u-8u*i))&255u)/255.;
    linear[i]=v<=0.04045 ? v/12.92 : pow((v+0.055)/1.055,2.4);
  }
  double r=linear[0],g=linear[1],b=linear[2];
  double l=cbrt(0.4122214708*r+0.5363325363*g+0.0514459929*b);
  double m=cbrt(0.2119034982*r+0.6806995451*g+0.1073969566*b);
  double s=cbrt(0.0883024619*r+0.2817188376*g+0.6299787005*b);
  return (Color){{0.2104542553*l+0.7936177850*m-0.0040720468*s,
                  1.9779984951*l-2.4285922050*m+0.4505937099*s,
                  0.0259040371*l+0.7827717662*m-0.8086757660*s}};
}
static uint32_t from_lab(Color color) {
  double L=color.v[0],a=color.v[1],b=color.v[2];
  double l=L+0.3963377774*a+0.2158037573*b;
  double m=L-0.1055613458*a-0.0638541728*b;
  double s=L-0.0894841775*a-1.2914855480*b;
  l=l*l*l;m=m*m*m;s=s*s*s;
  double linear[]={
    4.0767416621*l-3.3077115913*m+0.2309699292*s,
    -1.2684380046*l+2.6097574011*m-0.3413193965*s,
    -0.0041960863*l-0.7034186147*m+1.7076147010*s
  };
  uint32_t rgb=0;
  for(unsigned i=0;i<3;i++) {
    double v=fmax(0.,fmin(1.,linear[i]));
    double srgb=v<=0.0031308 ? 12.92*v : 1.055*pow(v,1./2.4)-0.055;
    rgb=(rgb<<8u)|(uint32_t)floor(255.*srgb+0.5);
  }
  return rgb;
}
static double channel_error(const unsigned char *alpha,const Color *samples,unsigned ch,double fg,double bg) {
  double error=0.;
  for(unsigned p=0;p<128;p++) {
    double a=alpha[p]/255.;
    double delta=samples[p].v[ch]-(a*fg+(1.-a)*bg);
    error+=delta*delta;
  }
  return ch==0 ? error*1.5625 : error;
}
static double actual_error(const unsigned char *alpha,const Color *samples,uint32_t fg,uint32_t bg) {
  Color f=to_lab(fg),b=to_lab(bg);
  double error=0.;
  for(unsigned ch=0;ch<3;ch++) error+=channel_error(alpha,samples,ch,f.v[ch],b.v[ch]);
  return error;
}
/* Direct per-pixel sums in double precision, independent of the rectangle statistics.
 * Consider the stationary point and the closest point on each edge of the Lab box. */
static void reference_colors(const unsigned char *alpha,const Color *samples,uint32_t *fg,uint32_t *bg) {
  Color f,b;
  for(unsigned ch=0;ch<3;ch++) {
    double mean=0.,aa=0.,ab=0.,bb=0.,sf=0.,sb=0.;
    for(unsigned p=0;p<128;p++) {
      double a=alpha[p]/255.,v=samples[p].v[ch];
      mean+=v;
      aa+=a*a;ab+=a*(1.-a);bb+=(1.-a)*(1.-a);
      sf+=v*a;sb+=v*(1.-a);
    }
    double det=aa*bb-ab*ab;
    if(det<=1e-10) {
      f.v[ch]=b.v[ch]=mean/128.;
      continue;
    }
    double low=ch==0 ? 0. : -0.5,high=ch==0 ? 1. : 0.5;
    double best=INFINITY;
    for(unsigned edge=0;edge<5;edge++) {
      double x,y;
      if(edge==0) {
        x=(sf*bb-sb*ab)/det;
        y=(sb*aa-sf*ab)/det;
        if(x<low || x>high || y<low || y>high) continue;
      } else if(edge<=2) {
        x=edge==1 ? low : high;
        y=fmax(low,fmin(high,(sb-x*ab)/bb));
      } else {
        y=edge==3 ? low : high;
        x=fmax(low,fmin(high,(sf-y*ab)/aa));
      }
      double error=channel_error(alpha,samples,ch,x,y);
      if(error<best) { best=error;f.v[ch]=x;b.v[ch]=y; }
    }
  }
  *fg=from_lab(f);
  *bg=from_lab(b);
}

static int colors_agree(uint32_t actual,uint32_t expected) {
  for(unsigned shift=0;shift<24;shift+=8) {
    if(abs((int)((actual>>shift)&255)-(int)((expected>>shift)&255))>1) return 0;
  }
  return 1;
}
static const unsigned char *find_coverage(const unsigned char *bytes,uint32_t count,uint32_t codepoint) {
  for(uint32_t i=0;i<count;i++) {
    const unsigned char *record=bytes+GLYPH_ATLAS_HEADER_BYTES+i*144;
    if(glyph_word(record)==codepoint) return record+16;
  }
  return NULL;
}
static void dispatch(WGPUCommandEncoder encoder,WGPUComputePipeline pipeline,WGPUBindGroup group,uint32_t cells) {
  WGPUComputePassEncoder pass=wgpuCommandEncoderBeginComputePass(encoder,NULL);
  wgpuComputePassEncoderSetPipeline(pass,pipeline);
  wgpuComputePassEncoderSetBindGroup(pass,0,group,0,NULL);
  wgpuComputePassEncoderDispatchWorkgroups(pass,cells,1,1);
  wgpuComputePassEncoderEnd(pass);
  DROP(ComputePassEncoder,pass);
}
static int accepts_atlas(const unsigned char *bytes,size_t size) {
  size_t n=0;uint32_t *decoded=glyph_atlas_decode(bytes,size,&n);
  int accepted=decoded!=NULL;free(decoded);return accepted;
}
static int check_loader(void) {
  /* Fixed two-record fixture: malformed-input checks must not depend on the
   * supplied repertoire, which may contain only the mandatory blank glyph. */
  const unsigned char valid[12+2*144]={
    [0]=0x47,[1]=0x54,[2]=0x4c,[3]=0x41,[4]=2,[8]=144,
    [12]=32,[20]=8,[24]=16,
    [156]=33,[164]=8,[168]=16,[172]=255
  };
  const struct {unsigned offset;uint32_t value;} mutations[]={
    {0,0},{4,0},{4,1},{4,3},{4,UINT32_MAX},{8,16},{28,1},
    {156,32},{24,8},{20,16},{16,2},{156,0xd800}
  };
  if(!accepts_atlas(valid,sizeof(valid)) || accepts_atlas(valid,sizeof(valid)-1)) return 0;
  unsigned char copy[sizeof(valid)];memcpy(copy,valid,sizeof(copy));
  copy[4]=1;
  if(!accepts_atlas(copy,12+144)) return 0;
  for(unsigned m=0;m<sizeof(mutations)/sizeof(mutations[0]);m++) {
    unsigned offset=mutations[m].offset;
    if(offset>sizeof(copy)-4) return 0;
    memcpy(copy,valid,sizeof(copy));
    for(unsigned i=0;i<4;i++) copy[offset+i]=(unsigned char)(mutations[m].value>>(8*i));
    if(accepts_atlas(copy,sizeof(copy))) return 0;
  }
  printf("PASS: %zu atlas loader cases\n",3+sizeof(mutations)/sizeof(mutations[0]));
  return 1;
}
static uint32_t sample_word(uint32_t rgb, uint32_t material) {
  return ((rgb&255u)<<16u)|(rgb&0xff00u)|(rgb>>16u)|(material<<24u);
}
static int check_stage_visuals(Renderer *r, WGPUBindGroup group, WGPUBuffer options,
                               WGPUBuffer input, WGPUBuffer output, WGPUBuffer staging) {
  const uint32_t light=0xf9f0e6, ink=0x10181b, weak=0x406080;
  uint32_t cell_colors[6]={0};
  for(unsigned variant=0;variant<6;variant++) {
    StageUniform visual={1,1,1,2,0,light,ink,0};
    uint32_t samples[256]={0};
    uint32_t paper=light;
    if(variant==3) {
      visual.color_mode=1;
      visual.backdrop_rgb=visual.foreground_rgb=paper=weak;
    } else if(variant>=4) {
      visual.mode=1;
      visual.color_mode=1;
      if(variant==4) {
        visual.backdrop_rgb=paper=stage;
        visual.foreground_rgb=light;
      }
    }
    for(unsigned p=0;p<128;p++) {
      const unsigned x=p%8,y=p/8;
      const int covered=variant>=4 || (variant==0 ? p<31 : variant==1 ? p<32 : y<8);
      const int shine=(variant==2 || variant==3) && x>=2 && x<4 && y>=2 && y<4;
      const uint32_t rgb=shine ? 0xffffff : 0x202020;
      samples[p*2]=sample_word(covered ? rgb : paper,covered ? 7 : 0);
      samples[p*2+1]=covered ? 0x3f800000 : 0;
    }
    wgpuQueueWriteBuffer(r->queue,options,0,&visual,sizeof(visual));
    wgpuQueueWriteBuffer(r->queue,input,0,samples,sizeof(samples));
    WGPUCommandEncoder encoder=wgpuDeviceCreateCommandEncoder(r->device,NULL);
    dispatch(encoder,r->adaptive,group,1);
    wgpuCommandEncoderCopyBufferToBuffer(encoder,output,0,staging,0,20);
    WGPUCommandBuffer command=wgpuCommandEncoderFinish(encoder,NULL);
    if(atomic_load(&r->lifecycle.failed)) {
      fprintf(stderr,"Stage visuals: %s\n",avatar_gpu_error(r));
      DROP(CommandBuffer,command);DROP(CommandEncoder,encoder);
      return 0;
    }
    wgpuQueueSubmit(r->queue,1,&command);
    DROP(CommandBuffer,command);DROP(CommandEncoder,encoder);
    Readback *readback=map_readback(r,staging,20);
    if(!readback) return 0;
    double deadline=monotonic_seconds()+10.;
    int status=0;
    while((status=poll_readback(r,readback))==0 && monotonic_seconds()<deadline) yield_readback();
    if(status!=1) {
      release_readback(readback);
      fprintf(stderr,"Stage visual readback failed: %s\n",avatar_gpu_error(r));
      return 0;
    }
    const uint32_t *cells=wgpuBufferGetConstMappedRange(staging,0,20);
    const uint32_t codepoint=cells[0],fg=cells[1];
    int valid=cells[2]==paper && cells[3]==7 && cells[4]==0x3f800000;
    if(variant<4) {
      valid=valid && (variant==0 ? codepoint==32u && fg==paper : codepoint==0x2580u);
      if(variant==2) valid=valid && fg>cell_colors[1];
      if(variant==3) valid=valid && (fg>>16)==((fg>>8)&255u) && (fg>>16)==(fg&255u);
    } else {
      Color paper_lab=to_lab(paper),ink_lab=to_lab(visual.foreground_rgb),sprite=to_lab(0x202020);
      double amount=0.38+0.36*(variant==4 ? sprite.v[0] : 1.-sprite.v[0]);
      uint32_t expected=from_lab((Color){{paper_lab.v[0]+(ink_lab.v[0]-paper_lab.v[0])*amount,
                                         ink_lab.v[1]*amount,ink_lab.v[2]*amount}});
      valid=valid && codepoint>=0x2801u && codepoint<=0x28ffu && colors_agree(fg,expected);
      if(variant==5)
        valid=valid && __builtin_popcount(codepoint-0x2800u)>__builtin_popcount(cell_colors[4]);
    }
    cell_colors[variant]=variant<4 ? fg : codepoint-0x2800u;
    if(!valid)
      fprintf(stderr,"Stage visual fixture %u: U+%04X %06X/%06X pick=%u/%08X\n",
              variant,codepoint,fg,cells[2],cells[3],cells[4]);
    wgpuBufferUnmap(staging);
    release_readback(readback);
    if(!valid) return 0;
  }
  puts("PASS: 6 Pixel and Braille stage visual fixtures (coverage, catchlight, palette, polarity, mono, picking)");
  return 1;
}
int main(int argc,char **argv) {
  if(argc<3 || argc>4){fprintf(stderr,"Usage: check-glyphs SHADER_DIRECTORY STUDIO_BIN [GPU]\n");return 2;}
  if(!check_loader()){fprintf(stderr,"Atlas loader checks failed\n");return 1;}
  char error[4096];
  AvatarAsset assets[AVATAR_ASSET_COUNT] = {0};
  Renderer *r = NULL;
  unsigned char *bytes = NULL;
  WGPUBuffer probe_glyphs = NULL, input = NULL, output = NULL, staging = NULL, options = NULL, previous = NULL;
  WGPUShaderModule module = NULL;
  WGPUComputePipeline pipeline_check = NULL;
  WGPUBindGroupLayout layout = NULL, main_layout = NULL;
  WGPUBindGroup group = NULL, main_group = NULL;
  Readback *readback = NULL;
  int result = 1;

  if (!read_assets(assets, argv[1], argv[2])) goto cleanup;
  r=avatar_gpu_create_from_assets_v2(assets,AVATAR_ASSET_COUNT,0,1,argc==4?argv[3]:NULL,error,sizeof(error));
  if(!r){fprintf(stderr,"%s\n",error);goto cleanup;}
  printf("GPU: %s\n",avatar_gpu_description(r));
  const AvatarAsset *required[AVATAR_ASSET_COUNT] = {0};
  if (!resolve_assets(r, assets, AVATAR_ASSET_COUNT, required)) goto cleanup;
  size_t size = required[Glyphs]->size;
  bytes = malloc(size);
  if(!bytes) goto cleanup;
  memcpy(bytes, required[Glyphs]->data, size);
  const uint32_t shipped_count=glyph_word(bytes+4);
  uint32_t glyph_count=shipped_count;
  /* Exercise a graded ramp and a uniform-coverage singular system without a host font. */
  unsigned char custom[2*144]={0};
  const uint32_t last=glyph_word(bytes+size-144);
  if(last<0x10fffdu && size+sizeof(custom)<=GLYPH_ATLAS_MAX_BYTES) {
    for(unsigned g=0;g<2;g++) {
      unsigned char *record=custom+g*144;
      uint32_t cp=(last<0xffffu ? 0x10000u : last+1u)+g;
      for(unsigned i=0;i<4;i++) record[i]=(unsigned char)(cp>>(8*i));
      record[8]=8;record[12]=16;
      for(unsigned p=0;p<128;p++) record[16+p]=g==0 ? (unsigned char)((p%8)*255/7) : 95;
    }
    unsigned char *expanded=realloc(bytes,size+sizeof(custom));
    if(!expanded) goto cleanup;
    bytes=expanded;
    memcpy(bytes+size,custom,sizeof(custom));
    size+=sizeof(custom);
    glyph_count+=2;
    for(unsigned i=0;i<4;i++) bytes[4+i]=(unsigned char)(glyph_count>>(8*i));
  }
  size_t geometry_bytes=0;
  uint32_t *geometry=glyph_atlas_decode(bytes,size,&geometry_bytes);
  if(!geometry) { fprintf(stderr,"Probe atlas is invalid\n");goto cleanup; }
  probe_glyphs=buffer(r,geometry_bytes,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,geometry);
  free(geometry);
  size_t shader_size=0;unsigned char *original=join_shader(r,required[Adaptive],required[StageVisuals],&shader_size);
  if (!original) goto cleanup;
  char *code=malloc(shader_size+strlen(probe)+1);
  if(!code) { free(original);goto cleanup; }
  memcpy(code,original,shader_size);strcpy(code+shader_size,probe);free(original);
  WGPUShaderSourceWGSL wgsl=WGPU_SHADER_SOURCE_WGSL_INIT;wgsl.code=S(code);
  WGPUShaderModuleDescriptor module_desc=WGPU_SHADER_MODULE_DESCRIPTOR_INIT;module_desc.nextInChain=&wgsl.chain;
  module=wgpuDeviceCreateShaderModule(r->device,&module_desc);free(code);
  WGPUComputePipelineDescriptor pipeline_desc=WGPU_COMPUTE_PIPELINE_DESCRIPTOR_INIT;
  pipeline_desc.compute.module=module;pipeline_desc.compute.entryPoint=S("checkGlyph");
  pipeline_check=wgpuDeviceCreateComputePipeline(r->device,&pipeline_desc);
  if(atomic_load(&r->lifecycle.failed)){fprintf(stderr,"%s\n",avatar_gpu_error(r));goto cleanup;}
  size_t probe_size=(glyph_count+1)*20;
  size_t out_size=probe_size+20;
  input=buffer(r,128*8,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,NULL);
  output=buffer(r,out_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopySrc,NULL);
  staging=buffer(r,out_size,WGPUBufferUsage_MapRead|WGPUBufferUsage_CopyDst,NULL);
  const uint32_t opts[]={1,1,1,0,0,stage,0xe8f6f5,0};
  options=buffer(r,sizeof(opts),WGPUBufferUsage_Uniform|WGPUBufferUsage_CopyDst,opts);
  WGPUBindGroupEntry entries[4];
  for(unsigned i=0;i<4;i++)entries[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
  entries[0].binding=2;entries[0].buffer=probe_glyphs;entries[0].size=geometry_bytes;
  entries[1].binding=4;entries[1].buffer=output;entries[1].size=probe_size;
  entries[2].binding=6;entries[2].buffer=input;entries[2].size=128*8;
  entries[3].binding=3;entries[3].buffer=options;entries[3].size=sizeof(opts);
  layout=wgpuComputePipelineGetBindGroupLayout(pipeline_check,0);
  group=bind(r,layout,entries,4);
  const unsigned char *half_block=find_coverage(bytes,shipped_count,0x258c);
  const unsigned char *sextant=find_coverage(bytes,shipped_count,0x1fb00);
  const unsigned char *diagonal=find_coverage(bytes,shipped_count,0x1fb3c);
  const struct {
    const char *name;
    const unsigned char *pattern;
    double lightness,span,half_mix;
    uint32_t codepoint,foreground,background;
  } chars_fixtures[]={
    {"uniform color skips dither",                sextant,0.60,0.000,0.00,0x20,0x808080,0x808080},
    {"flat detail uses Space with gradient dither",sextant,0.60,0.016,0.00,0x20,0x7f7f7f,0x7f7f7f},
    {"subtle mosaic tie prefers a half block",     sextant,0.60,0.032,0.45,0x258c,0,0},
    {"sharp sextant keeps detail",                sextant,0.22,0.620,0.00,0x1fb00,0xcacaca,0x1b1b1b},
    {"sharp diagonal keeps detail",              diagonal,0.22,0.620,0.00,0x1fb3c,0xcacaca,0x1b1b1b},
  };
  const unsigned chars_count=half_block && sextant && diagonal ? sizeof(chars_fixtures)/sizeof(chars_fixtures[0]) : 0;
  previous=buffer(r,128*4,WGPUBufferUsage_Storage,NULL);
  main_layout=wgpuComputePipelineGetBindGroupLayout(r->adaptive,0);
  WGPUBindGroupEntry main_entries[5];
  const WGPUBuffer buffers[]={r->glyphs,options,output,previous,input};
  const size_t lengths[]={r->glyph_bytes,sizeof(opts),20,128*4,128*8};
  for(unsigned i=0;i<5;i++) {
    main_entries[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
    main_entries[i].binding=fit_bindings[i];
    main_entries[i].buffer=buffers[i];
    main_entries[i].size=lengths[i];
  }
  main_group=bind(r,main_layout,main_entries,5);
  double maximum_residual_difference=0;
  unsigned seed=0x12345678;
  const unsigned color_fixtures=12;
  const unsigned braille_count=sizeof(braille_fixtures)/sizeof(braille_fixtures[0]);
  const unsigned chars_start=color_fixtures+braille_count;
  const unsigned fixtures=chars_start+chars_count;
  for(unsigned fixture=0;fixture<fixtures;fixture++) {
    uint32_t samples[256]={0};
    Color lab[128];
    const BrailleFixture *braille=fixture>=color_fixtures && fixture<chars_start ? &braille_fixtures[fixture-color_fixtures] : NULL;
    const unsigned chars=fixture>=chars_start;
    const unsigned c=chars ? fixture-chars_start : 0;
    for(unsigned p=0;p<128;p++) {
      uint32_t rgb=0,material=1;
      if(braille) {
        unsigned x=p%8,y=p/8;
        unsigned q=x/4*4+y/4;
        unsigned pixel=y%4*4+x%4;
        int detail=(braille->detail_subcells&(1u<<q)) && pixel<braille->detail_pixels;
        material=pixel<braille->counts[q] ? (detail && braille->detail_material ? braille->detail_material : 1) : 0;
        rgb=material ? (detail ? braille->detail : braille->surface) : stage;
      } else if(chars) {
        double mix=chars_fixtures[c].half_mix;
        double coverage=((1.-mix)*chars_fixtures[c].pattern[p]+mix*half_block[p])/255.;
        rgb=from_lab((Color){{chars_fixtures[c].lightness+chars_fixtures[c].span*coverage,0.,0.}});
      } else {
        for(unsigned ch=0;ch<3;ch++) {
          seed=1664525u*seed+1013904223u;
          unsigned v;
          if(fixture==0)v=0;
          else if(fixture==1)v=255;
          else if(fixture==2)v=127;
          else if(fixture==3)v=p%8<4?255:0;
          else if(fixture==4)v=(p%8)*255/7;
          else if(fixture==5)v=126+(seed>>30);
          else if(fixture==6)v=p%9==0?255:0;
          else if(fixture==7)v=(p%8+p/8)*255/22;
          else if(fixture==8)v=p/8<8?255:0;
          else if(fixture==9)v=(p/8)*255/15;
          else v=seed>>24;
          rgb|=v<<(16u-8u*ch);
        }
      }
      lab[p]=to_lab(rgb);
      samples[p*2]=((rgb&255u)<<16u)|(rgb&0xff00u)|(rgb>>16u)|(material<<24u);
    }
    if(braille) {
      samples[1]=braille->previous;
      samples[3]=braille->cell_x;
    }
    wgpuQueueWriteBuffer(r->queue,input,0,samples,sizeof(samples));
    WGPUCommandEncoder encoder=wgpuDeviceCreateCommandEncoder(r->device,NULL);
    dispatch(encoder,pipeline_check,group,glyph_count+1);
    wgpuCommandEncoderCopyBufferToBuffer(encoder,output,0,staging,0,probe_size);
    if(chars) {
      dispatch(encoder,r->adaptive,main_group,1);
      wgpuCommandEncoderCopyBufferToBuffer(encoder,output,0,staging,probe_size,20);
    }
    WGPUCommandBuffer command=wgpuCommandEncoderFinish(encoder,NULL);wgpuQueueSubmit(r->queue,1,&command);
    DROP(CommandBuffer,command);DROP(CommandEncoder,encoder);
    readback=map_readback(r,staging,out_size);
    if(!readback) goto cleanup;
    double deadline=monotonic_seconds()+10.;
    int state=0;while((state=poll_readback(r,readback))==0 && monotonic_seconds()<deadline)yield_readback();
    if(state!=1){fprintf(stderr,"Readback failed: %s\n",avatar_gpu_error(r));goto cleanup;}
    const uint32_t *data=wgpuBufferGetConstMappedRange(staging,0,out_size);
    for(uint32_t g=0;g<glyph_count;g++) {
      const unsigned char *record=bytes+GLYPH_ATLAS_HEADER_BYTES+g*144;
      const unsigned char *alpha=record+16;
      uint32_t fg=data[g*5+1],bg=data[g*5+2],reference_fg,reference_bg;
      reference_colors(alpha,lab,&reference_fg,&reference_bg);
      double actual=actual_error(alpha,lab,fg,bg);
      float reported,direct;memcpy(&reported,data+g*5+3,4);memcpy(&direct,data+g*5+4,4);
      double difference=fabs(actual-reported);
      if(difference>maximum_residual_difference) maximum_residual_difference=difference;
      if(!isfinite(reported)||!isfinite(direct)||difference>0.00015||fabs(actual-direct)>0.00006||
         !colors_agree(fg,reference_fg)||!colors_agree(bg,reference_bg)) {
        fprintf(stderr,"Mismatch fixture=%u U+%04X fg=%06x/%06x bg=%06x/%06x score_difference=%g direct_difference=%g\n",
                fixture,glyph_word(record),fg,reference_fg,bg,reference_bg,difference,fabs(actual-direct));goto cleanup;
      }
    }
    const uint32_t *dots=data+glyph_count*5;
    if(braille && (dots[0]!=braille->mask || !colors_agree(dots[1],braille->foreground) ||
                   dots[2]!=stage)) {
      fprintf(stderr,"Braille %s mismatch: mask=%02x/%02x fg=%06x/%06x bg=%06x/%06x\n",
              braille->name,dots[0],braille->mask,dots[1],braille->foreground,dots[2],stage);
      goto cleanup;
    }
    const uint32_t *selected=dots+5;
    if(chars && (selected[0]!=chars_fixtures[c].codepoint ||
                 (chars_fixtures[c].background!=0 &&
                  (!colors_agree(selected[1],chars_fixtures[c].foreground) ||
                   !colors_agree(selected[2],chars_fixtures[c].background))))) {
      fprintf(stderr,"Chars %s mismatch: U+%04X/U+%04X fg=%06x/%06x bg=%06x/%06x\n",
              chars_fixtures[c].name,selected[0],chars_fixtures[c].codepoint,
              selected[1],chars_fixtures[c].foreground,selected[2],chars_fixtures[c].background);
      goto cleanup;
    }
    wgpuBufferUnmap(staging);release_readback(readback);readback=NULL;
  }
  printf("PASS: %u GPU fits versus CPU weighted Oklab oracle (%u atlas and %u custom glyphs x %u fixtures); max score error %.8f SSE\n",
         glyph_count*fixtures,shipped_count,glyph_count-shipped_count,fixtures,maximum_residual_difference);
  if(chars_count) printf("PASS: %u Chars selection and dither fixtures\n",chars_count);
  printf("PASS: %u Braille halftone fixtures, including per-dot history\n",braille_count);
  result=check_stage_visuals(r,main_group,options,input,output,staging) ? 0 : 1;
cleanup:
  if(readback) { wgpuBufferUnmap(staging);release_readback(readback); }
  DROP(BindGroup,main_group);DROP(BindGroupLayout,main_layout);DROP(Buffer,options);DROP(Buffer,previous);
  DROP(BindGroup,group);DROP(BindGroupLayout,layout);DROP(Buffer,input);DROP(Buffer,output);DROP(Buffer,staging);DROP(Buffer,probe_glyphs);
  DROP(ComputePipeline,pipeline_check);DROP(ShaderModule,module);
  free(bytes);
  avatar_gpu_destroy(r);
  free_assets(assets);
  return result;
}
