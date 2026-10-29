/* Build-time preprocessing; the renderer only loads the resulting bounded asset. */
#include <stdio.h>
#include <stdlib.h>
#include "studio-environment.h"
#include "../../src/Galatea.App/Avatar/Native/studio-format.h"
static int write_words(FILE *file,const uint16_t *data,size_t count) {
  for(size_t i=0;i<count;i++) {
    unsigned char bytes[2]={(unsigned char)data[i],(unsigned char)(data[i]>>8)};
    if(fwrite(bytes,1,2,file)!=2) return 0;
  }
  return 1;
}
int main(int argc,char **argv) {
  if(argc!=2) {fprintf(stderr,"Usage: studio-assets OUTPUT\n");return 2;}
  FILE *file=fopen(argv[1],"wb");
  uint16_t *pixels=malloc(STUDIO_WIDTH*STUDIO_HEIGHT*8);
  if(!file || !pixels) {if(file) fclose(file);free(pixels);return 1;}
  const uint16_t header[4]={STUDIO_MAGIC&65535u,STUDIO_MAGIC>>16,STUDIO_LEVELS,0};
  int ok=write_words(file,header,4);
  for(int level=0;level<STUDIO_LEVELS && ok;level++) {
    int width=STUDIO_WIDTH>>level,height=STUDIO_HEIGHT>>level;
    studio_prefilter(pixels,width,height,(float)level/(STUDIO_LEVELS-1));
    ok=write_words(file,pixels,(size_t)width*height*4);
  }
  if(ok) {
    studio_brdf(pixels,STUDIO_BRDF_SIZE);
    ok=write_words(file,pixels,STUDIO_BRDF_SIZE*STUDIO_BRDF_SIZE*4);
  }
  if(ftell(file)!=(long)studio_data_size()) ok=0;
  free(pixels);if(fclose(file)) ok=0;
  if(!ok) {remove(argv[1]);fprintf(stderr,"Studio asset generation failed.\n");return 1;}
  return 0;
}
