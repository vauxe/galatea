#ifndef GALATEA_STUDIO_FORMAT_H
#define GALATEA_STUDIO_FORMAT_H
#include <stddef.h>
#include <stdint.h>
/* Fixed little-endian binary16 studio reflection data, version 1. */
#define STUDIO_MAGIC 0x31545347u
#define STUDIO_LEVELS 7
#define STUDIO_WIDTH 256
#define STUDIO_HEIGHT 128
#define STUDIO_BRDF_SIZE 128
static size_t studio_data_size(void) {
  size_t size=8+STUDIO_BRDF_SIZE*STUDIO_BRDF_SIZE*8;
  for(int level=0;level<STUDIO_LEVELS;level++) size+=(STUDIO_WIDTH>>level)*(STUDIO_HEIGHT>>level)*8;
  return size;
}
static inline int studio_data_decode(unsigned char *data,size_t size) {
  if(!data || size!=studio_data_size() || data[0]!='G' || data[1]!='S' || data[2]!='T' || data[3]!='1' ||
     data[4]!=STUDIO_LEVELS || data[5] || data[6] || data[7]) return 0;
  uint16_t *pixels=(uint16_t *)(data+8);
  for(size_t i=0;i<(size-8)/2;i++) {
    unsigned value=data[8+i*2]|((unsigned)data[9+i*2]<<8);
    if((value&0x8000u) || (value&0x7c00u)==0x7c00u) return 0;
    pixels[i]=(uint16_t)value;
  }
  return 1;
}
#endif
