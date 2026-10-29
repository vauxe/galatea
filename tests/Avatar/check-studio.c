/* CPU checks for bounded deterministic studio reflection preprocessing. */
#include <stdio.h>
#include <stdlib.h>
#include "../../tools/Avatar/studio-environment.h"
#include "../../src/Galatea.App/Avatar/Native/studio-format.h"
#define CHECK(condition,message) do { if(!(condition)) { fprintf(stderr,"FAIL: %s\n",message);return 1; } } while(0)
static float decode_half(uint16_t value) {
  unsigned exponent=(value>>10)&31,mantissa=value&1023;
  return exponent ? ldexpf(1.f+mantissa/1024.f,(int)exponent-15) : ldexpf((float)mantissa,-24);
}
int main(int argc,char **argv) {
  CHECK(argc==2,"supply the generated studio.bin path");
  CHECK(studio_half_bits(0.f)==0 && studio_half_bits(1.f)==0x3C00 &&
        studio_half_bits(0.5f)==0x3800 && studio_half_bits(65504.f)==0x7BFF &&
        studio_half_bits(ldexpf(1.f,-24))==1,"binary16 encoding preserves known values");
  uint16_t *pixels=malloc(128u*128u*8u),*repeat=malloc(64u*32u*8u);
  CHECK(pixels && repeat,"test staging allocation");
  studio_prefilter(pixels,64,32,0.4f);studio_prefilter(repeat,64,32,0.4f);
  CHECK(memcmp(pixels,repeat,64u*32u*8u)==0,"studio reflections are deterministic");
  float peaks[2]={0,0};
  for(int level=0;level<2;level++) {
    studio_prefilter(pixels,64,32,(float)level);
    for(int i=0;i<64*32;i++) for(int channel=0;channel<3;channel++) {
      float v=decode_half(pixels[i*4+channel]);
      CHECK(isfinite(v) && v>=0 && v<16,"prefilter radiance remains finite and bounded");
      peaks[level]=fmaxf(peaks[level],v);
    }
  }
  CHECK(peaks[0]>5 && peaks[1]<peaks[0]*0.5f,"roughness spreads bright reflection panels");
  studio_brdf(pixels,128);float maximum=0;
  for(int i=0;i<128*128;i++) {
    float a=decode_half(pixels[i*4]),b=decode_half(pixels[i*4+1]);
    CHECK(isfinite(a) && isfinite(b) && a>=0 && b>=0,"BRDF coefficients remain finite and positive");
    maximum=fmaxf(maximum,a+b);
  }
  CHECK(maximum<=1.1f,"unit-reflectance BRDF does not create excessive energy");
  float smooth=decode_half(pixels[(6*128+64)*4])+decode_half(pixels[(6*128+64)*4+1]);
  float rough=decode_half(pixels[(120*128+64)*4])+decode_half(pixels[(120*128+64)*4+1]);
  CHECK(rough<smooth,"rough surfaces lose energy through microfacet masking");
  free(repeat);free(pixels);
  FILE *file=fopen(argv[1],"rb");CHECK(file,"generated asset exists");
  size_t size=studio_data_size();unsigned char *bytes=malloc(size);pixels=malloc(STUDIO_WIDTH*STUDIO_HEIGHT*8);
  CHECK(bytes && pixels,"asset comparison buffers");
  CHECK(fread(bytes,1,size,file)==size && fgetc(file)==EOF,"exact generated asset size");fclose(file);
  CHECK(bytes[0]=='G' && bytes[1]=='S' && bytes[2]=='T' && bytes[3]=='1' && bytes[4]==STUDIO_LEVELS && bytes[5]==0 && bytes[6]==0 && bytes[7]==0,"asset format header");
  size_t offset=8;
  for(int level=0;level<=STUDIO_LEVELS;level++) {
    int width=level<STUDIO_LEVELS?STUDIO_WIDTH>>level:STUDIO_BRDF_SIZE;
    int height=level<STUDIO_LEVELS?STUDIO_HEIGHT>>level:STUDIO_BRDF_SIZE;
    if(level<STUDIO_LEVELS) studio_prefilter(pixels,width,height,(float)level/(STUDIO_LEVELS-1));
    else studio_brdf(pixels,STUDIO_BRDF_SIZE);
    for(int i=0;i<width*height*4;i++,offset+=2)
      CHECK(pixels[i]==(uint16_t)(bytes[offset]|((unsigned)bytes[offset+1]<<8)),"build-time data preserves runtime integration exactly");
  }
  CHECK(offset==size,"all reflection data compared");
  CHECK(!studio_data_decode(bytes,size-1),"truncated asset is rejected");
  bytes[0]^=1;CHECK(!studio_data_decode(bytes,size),"wrong format is rejected");bytes[0]^=1;
  unsigned char low=bytes[8],high=bytes[9];bytes[8]=0;bytes[9]=0x7c;
  CHECK(!studio_data_decode(bytes,size),"infinite coefficient is rejected");bytes[8]=low;bytes[9]=high;
  CHECK(studio_data_decode(bytes,size),"generated asset is admitted");free(bytes);free(pixels);
  printf("PASS: studio HDR prefilter and BRDF integration (maximum unit-reflectance gain %.5f)\n",maximum);
  return 0;
}
