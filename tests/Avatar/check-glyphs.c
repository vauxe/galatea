/* Optional hardware qualification. Includes the bridge to use its real loader,
 * shader, adapter selection, and bounded readback without a production test API. */
#include "../../src/Galatea.App/Avatar/Native/wgpu-renderer.c"

static const char *probe =
"\n@compute @workgroup_size(128) fn checkGlyph(@builtin(workgroup_id) group:vec3<u32>,@builtin(local_invocation_index) lane:u32) {\n"
" samples[lane]=unpack(source[lane].x);workgroupBarrier();\n"
" if lane==0u { total=vec3(0u);pixelEnergy=0u;\n"
" for(var p=0u;p<128u;p++){total+=samples[p];pixelEnergy+=dot3(samples[p],samples[p]);}\n"
" for(var y=0u;y<17u;y++){for(var x=0u;x<9u;x++){var sum=vec3(0u);\n"
" for(var v=0u;v<y;v++){for(var u=0u;u<x;u++){sum+=samples[v*8u+u];}}integral[y*9u+x]=vec4<i32>(vec3<i32>(sum),0);}}\n"
" let fit=evaluate(group.x);cells[group.x]=Cell(group.x,fit.foreground,fit.background,bitcast<u32>(fit.error),bitcast<u32>(residual(fit)));}\n"
"}\n";

static double actual_error(const unsigned char *alpha,const uint32_t *samples,uint32_t fg,uint32_t bg) {
  double error=0;
  for(unsigned p=0;p<128;p++) for(unsigned ch=0;ch<3;ch++) {
    double a=alpha[p]/255.,f=(fg>>(16-ch*8))&255,b=(bg>>(16-ch*8))&255;
    double delta=((samples[p*2]>>(ch*8))&255)-(a*f+(1-a)*b);
    error+=delta*delta;
  }
  return error;
}
/* Independent integer-domain oracle: enumerate every foreground value, then
 * choose the nearest optimal background. Direct residuals avoid cancellation. */
static double reference_error(const unsigned char *alpha,const uint32_t *samples) {
  double result=0;
  for(unsigned ch=0;ch<3;ch++) {
    double ab=0,bb=0,sb=0;
    for(unsigned p=0;p<128;p++) {
      double a=alpha[p]/255.,b=1-a,v=(samples[p*2]>>(ch*8))&255;
      ab+=a*b;bb+=b*b;sb+=v*b;
    }
    double best=1e30;
    for(unsigned f=0;f<256;f++) {
      double b=bb ? floor(fmax(0,fmin(255,(sb-ab*f)/bb))+0.5) : f;
      double error=0;
      for(unsigned p=0;p<128;p++) {
        double a=alpha[p]/255.,v=(samples[p*2]>>(ch*8))&255;
        double delta=v-a*f-(1-a)*b;error+=delta*delta;
      }
      if(error<best) best=error;
    }
    result+=best;
  }
  return result;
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
  int glyph_count=(int)glyph_word(bytes+4);
  size_t shader_size=0;unsigned char *original=file_data(r,argv[1],"adaptive.wgsl",&shader_size);
  char *code=malloc(shader_size+strlen(probe)+1);memcpy(code,original,shader_size);strcpy(code+shader_size,probe);free(original);
  WGPUShaderSourceWGSL wgsl=WGPU_SHADER_SOURCE_WGSL_INIT;wgsl.code=S(code);
  WGPUShaderModuleDescriptor module_desc=WGPU_SHADER_MODULE_DESCRIPTOR_INIT;module_desc.nextInChain=&wgsl.chain;
  WGPUShaderModule module=wgpuDeviceCreateShaderModule(r->device,&module_desc);free(code);
  WGPUComputePipelineDescriptor pipeline_desc=WGPU_COMPUTE_PIPELINE_DESCRIPTOR_INIT;
  pipeline_desc.compute.module=module;pipeline_desc.compute.entryPoint=S("checkGlyph");
  WGPUComputePipeline pipeline_check=wgpuDeviceCreateComputePipeline(r->device,&pipeline_desc);
  if(atomic_load(&r->lifecycle.failed)){fprintf(stderr,"%s\n",avatar_gpu_error(r));return 1;}
  size_t out_size=glyph_count*20;
  WGPUBuffer input=buffer(r,128*8,WGPUBufferUsage_Storage|WGPUBufferUsage_CopyDst,NULL);
  WGPUBuffer output=buffer(r,out_size,WGPUBufferUsage_Storage|WGPUBufferUsage_CopySrc,NULL);
  WGPUBuffer staging=buffer(r,out_size,WGPUBufferUsage_MapRead|WGPUBufferUsage_CopyDst,NULL);
  WGPUBindGroupEntry entries[3];
  for(unsigned i=0;i<3;i++)entries[i]=(WGPUBindGroupEntry)WGPU_BIND_GROUP_ENTRY_INIT;
  entries[0].binding=2;entries[0].buffer=r->glyphs;entries[0].size=r->glyph_bytes;
  entries[1].binding=4;entries[1].buffer=output;entries[1].size=out_size;
  entries[2].binding=6;entries[2].buffer=input;entries[2].size=128*8;
  WGPUBindGroupLayout layout=wgpuComputePipelineGetBindGroupLayout(pipeline_check,0);
  WGPUBindGroup group=bind(r,layout,entries,3);
  double maximum_gap=0,maximum_residual_difference=0;
  unsigned seed=0x12345678;
  for(unsigned fixture=0;fixture<12;fixture++) {
    uint32_t samples[256]={0};
    for(unsigned p=0;p<128;p++) {
      uint32_t value=0;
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
        value|=v<<(ch*8);
      }
      samples[p*2]=value;
    }
    wgpuQueueWriteBuffer(r->queue,input,0,samples,sizeof(samples));
    WGPUCommandEncoder encoder=wgpuDeviceCreateCommandEncoder(r->device,NULL);
    WGPUComputePassEncoder pass=wgpuCommandEncoderBeginComputePass(encoder,NULL);
    wgpuComputePassEncoderSetPipeline(pass,pipeline_check);wgpuComputePassEncoderSetBindGroup(pass,0,group,0,NULL);
    wgpuComputePassEncoderDispatchWorkgroups(pass,glyph_count,1,1);wgpuComputePassEncoderEnd(pass);DROP(ComputePassEncoder,pass);
    wgpuCommandEncoderCopyBufferToBuffer(encoder,output,0,staging,0,out_size);
    WGPUCommandBuffer command=wgpuCommandEncoderFinish(encoder,NULL);wgpuQueueSubmit(r->queue,1,&command);
    DROP(CommandBuffer,command);DROP(CommandEncoder,encoder);
    Readback *readback=map_readback(r,staging,out_size);double deadline=monotonic_seconds()+10.;
    int state=0;while((state=poll_readback(r,readback))==0 && monotonic_seconds()<deadline)yield_readback();
    if(state!=1){fprintf(stderr,"Readback failed: %s\n",avatar_gpu_error(r));return 1;}
    const uint32_t *data=wgpuBufferGetConstMappedRange(staging,0,out_size);
    for(int g=0;g<glyph_count;g++) {
      const unsigned char *record=bytes+GLYPH_ATLAS_HEADER_BYTES+g*144;
      const unsigned char *alpha=record+16;
      double actual=actual_error(alpha,samples,data[g*5+1],data[g*5+2]);
      double oracle=reference_error(alpha,samples);
      float reported,direct;memcpy(&reported,data+g*5+3,4);memcpy(&direct,data+g*5+4,4);
      double gap=actual-oracle,difference=fabs(actual-reported);
      if(gap>maximum_gap)maximum_gap=gap;
      if(difference>maximum_residual_difference)maximum_residual_difference=difference;
      /* Rounding a continuous minimizer adds <= 128*(0.5^2)*3 = 96 SSE.
       * Two extra units allow float arithmetic at a constrained optimum. */
      if(!isfinite(reported)||!isfinite(direct)||gap>98.||difference>8.||fabs(actual-direct)>4.) {
        fprintf(stderr,"Mismatch fixture=%u U+%04X gap=%g score_difference=%g direct_difference=%g\n",fixture,glyph_word(record),gap,difference,fabs(actual-direct));return 1;
      }
    }
    wgpuBufferUnmap(staging);release_readback(readback);
  }
  printf("PASS: %d GPU fits versus independent integer-color oracle; max quantization gap %.6f SSE; max score error %.6f SSE\n",glyph_count*12,maximum_gap,maximum_residual_difference);
  DROP(BindGroup,group);DROP(BindGroupLayout,layout);DROP(Buffer,input);DROP(Buffer,output);DROP(Buffer,staging);
  DROP(ComputePipeline,pipeline_check);DROP(ShaderModule,module);free(bytes);avatar_gpu_destroy(r);return 0;
}
