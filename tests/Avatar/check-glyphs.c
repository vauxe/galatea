/* Optional hardware qualification. Includes the bridge to use its real loader,
 * shader, adapter selection, and bounded readback without a production test API. */
#include "../../src/Galatea.App/Avatar/Native/wgpu-renderer.c"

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
  uint32_t surface,detail,detail_subcells,cell_x,previous;
  uint32_t mask,foreground,background;
} BrailleFixture;

static const uint8_t empty[8]={0};
static const uint8_t half[8]={16,16,16,16,0,0,0,0};
static const uint8_t full[8]={16,16,16,16,16,16,16,16};
static const uint8_t near_full[8]={8,16,16,16,16,16,16,16};
static const uint8_t tiny[8]={0,0,0,2,0,0,0,0};
static const uint32_t stage=0x121216;
static const BrailleFixture braille_fixtures[]={
  {"empty stage",             empty,        0,        0,   0,0,     0,    0,0x121216,0x121216},
  {"silhouette",              half,  0x808080,        0,   0,0,     0, 0x07,0x848484,0x121216},
  {"neighbor Bayer phase",    half,  0x808080,        0,   0,1,     0, 0x05,0x848484,0x121216},
  {"flat interior",           full,  0xd8ab92,        0,   0,0,     0, 0xbf,0xd9ac93,0x201f25},
  {"near-full interior", near_full,  0xd8ab92,        0,   0,0,     0, 0xbf,0xd9ac93,0x16161b},
  {"local edge contrast",     full,  0x232323, 0xbebebe,   1,0,     0, 0x05,0x717171,0x0d1118},
  {"small silhouette",        tiny,  0x402f80,        0,   0,0,     0, 0x40,0x49398b,0x121216},
  {"chroma-weighted dots",    full,  0x924253, 0x507b82,0xaa,0,     0, 0x9f,0x83656e,0x171720},
  {"fall without history",    half,  0x7b7b7b,        0,   0,0,     0, 0x05,0x808080,0x121216},
  {"fall inside deadband",    half,  0x7b7b7b,        0,   0,0,0x2807, 0x07,0x808080,0x121216},
  {"rise without history",    half,  0x878787,        0,   0,0,     0, 0x07,0x8b8b8b,0x121216},
  {"rise inside deadband",    half,  0x878787,        0,   0,0,0x2805, 0x05,0x8b8b8b,0x121216},
  {"fall past deadband",      half,  0x666666,        0,   0,0,0x2807, 0x05,0x6c6c6c,0x121216},
  {"rise past deadband",      half,  0x999999,        0,   0,0,0x2805, 0x07,0x9c9c9c,0x121216},
  {"disocclusion clears dots",half,  0x808080,        0,   0,0,0x28ff, 0x07,0x848484,0x121216},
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
  return error;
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
int main(int argc,char **argv) {
  if(argc<2 || argc>3){fprintf(stderr,"Usage: check-glyphs SHADER_DIRECTORY [GPU]\n");return 2;}
  if(!check_loader()){fprintf(stderr,"Atlas loader checks failed\n");return 1;}
  char error[4096];
  Renderer *r=avatar_gpu_create(argv[1],0,1,argc==3?argv[2]:"auto",error,sizeof(error));
  if(!r){fprintf(stderr,"%s\n",error);return 1;}
  printf("GPU: %s\n",avatar_gpu_description(r));
  size_t size=0;unsigned char *bytes=file_data(r,argv[1],"glyphs.bin",&size);
  if(!bytes) return 1;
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
    if(!expanded) { free(bytes);return 1; }
    bytes=expanded;
    memcpy(bytes+size,custom,sizeof(custom));
    size+=sizeof(custom);
    glyph_count+=2;
    for(unsigned i=0;i<4;i++) bytes[4+i]=(unsigned char)(glyph_count>>(8*i));
  }
  size_t geometry_bytes=0;
  uint32_t *geometry=glyph_atlas_decode(bytes,size,&geometry_bytes);
  if(!geometry) { fprintf(stderr,"Probe atlas is invalid\n");return 1; }
  WGPUBuffer probe_glyphs=buffer(r,geometry_bytes,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,geometry);
  free(geometry);
  size_t shader_size=0;unsigned char *original=file_data(r,argv[1],"adaptive.wgsl",&shader_size);
  char *code=malloc(shader_size+strlen(probe)+1);memcpy(code,original,shader_size);strcpy(code+shader_size,probe);free(original);
  WGPUShaderSourceWGSL wgsl=WGPU_SHADER_SOURCE_WGSL_INIT;wgsl.code=S(code);
  WGPUShaderModuleDescriptor module_desc=WGPU_SHADER_MODULE_DESCRIPTOR_INIT;module_desc.nextInChain=&wgsl.chain;
  WGPUShaderModule module=wgpuDeviceCreateShaderModule(r->device,&module_desc);free(code);
  WGPUComputePipelineDescriptor pipeline_desc=WGPU_COMPUTE_PIPELINE_DESCRIPTOR_INIT;
  pipeline_desc.compute.module=module;pipeline_desc.compute.entryPoint=S("checkGlyph");
  WGPUComputePipeline pipeline_check=wgpuDeviceCreateComputePipeline(r->device,&pipeline_desc);
  if(atomic_load(&r->lifecycle.failed)){fprintf(stderr,"%s\n",avatar_gpu_error(r));return 1;}
  size_t out_size=(glyph_count+1)*20;
  WGPUBuffer input=buffer(r,128*8,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,NULL);
  WGPUBuffer output=buffer(r,out_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopySrc,NULL);
  WGPUBuffer staging=buffer(r,out_size,WGPUBufferUsage_MapRead|WGPUBufferUsage_CopyDst,NULL);
  WGPUBindGroupEntry entries[3];
  for(unsigned i=0;i<3;i++)entries[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
  entries[0].binding=2;entries[0].buffer=probe_glyphs;entries[0].size=geometry_bytes;
  entries[1].binding=4;entries[1].buffer=output;entries[1].size=out_size;
  entries[2].binding=6;entries[2].buffer=input;entries[2].size=128*8;
  WGPUBindGroupLayout layout=wgpuComputePipelineGetBindGroupLayout(pipeline_check,0);
  WGPUBindGroup group=bind(r,layout,entries,3);
  double maximum_residual_difference=0;
  unsigned seed=0x12345678;
  const unsigned color_fixtures=12;
  const unsigned braille_count=sizeof(braille_fixtures)/sizeof(braille_fixtures[0]);
  const unsigned fixtures=color_fixtures+braille_count;
  for(unsigned fixture=0;fixture<fixtures;fixture++) {
    uint32_t samples[256]={0};
    Color lab[128];
    const BrailleFixture *braille=fixture<color_fixtures ? NULL : &braille_fixtures[fixture-color_fixtures];
    for(unsigned p=0;p<128;p++) {
      uint32_t rgb=0,material=1;
      if(braille) {
        unsigned x=p%8,y=p/8;
        unsigned q=x/4*4+y/4;
        material=y%4*4+x%4<braille->counts[q];
        uint32_t color=(braille->detail_subcells&(1u<<q)) ? braille->detail : braille->surface;
        rgb=material ? color : stage;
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
    WGPUComputePassEncoder pass=wgpuCommandEncoderBeginComputePass(encoder,NULL);
    wgpuComputePassEncoderSetPipeline(pass,pipeline_check);wgpuComputePassEncoderSetBindGroup(pass,0,group,0,NULL);
    wgpuComputePassEncoderDispatchWorkgroups(pass,glyph_count+1,1,1);wgpuComputePassEncoderEnd(pass);DROP(ComputePassEncoder,pass);
    wgpuCommandEncoderCopyBufferToBuffer(encoder,output,0,staging,0,out_size);
    WGPUCommandBuffer command=wgpuCommandEncoderFinish(encoder,NULL);wgpuQueueSubmit(r->queue,1,&command);
    DROP(CommandBuffer,command);DROP(CommandEncoder,encoder);
    Readback *readback=map_readback(r,staging,out_size);double deadline=monotonic_seconds()+10.;
    int state=0;while((state=poll_readback(r,readback))==0 && monotonic_seconds()<deadline)yield_readback();
    if(state!=1){fprintf(stderr,"Readback failed: %s\n",avatar_gpu_error(r));return 1;}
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
                fixture,glyph_word(record),fg,reference_fg,bg,reference_bg,difference,fabs(actual-direct));return 1;
      }
    }
    const uint32_t *dots=data+glyph_count*5;
    if(braille && (dots[0]!=braille->mask || !colors_agree(dots[1],braille->foreground) ||
                   !colors_agree(dots[2],braille->background))) {
      fprintf(stderr,"Braille %s mismatch: mask=%02x/%02x fg=%06x/%06x bg=%06x/%06x\n",
              braille->name,dots[0],braille->mask,dots[1],braille->foreground,dots[2],braille->background);
      return 1;
    }
    wgpuBufferUnmap(staging);release_readback(readback);
  }
  printf("PASS: %u GPU fits versus CPU Oklab oracle (%u atlas and %u custom glyphs x %u fixtures); max score error %.8f SSE\n",
         glyph_count*fixtures,shipped_count,glyph_count-shipped_count,fixtures,maximum_residual_difference);
  printf("PASS: %u Braille halftone fixtures, including per-dot history\n",braille_count);
  DROP(BindGroup,group);DROP(BindGroupLayout,layout);DROP(Buffer,input);DROP(Buffer,output);DROP(Buffer,staging);DROP(Buffer,probe_glyphs);
  DROP(ComputePipeline,pipeline_check);DROP(ShaderModule,module);free(bytes);avatar_gpu_destroy(r);return 0;
}
