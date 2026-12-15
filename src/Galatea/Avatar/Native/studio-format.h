#ifndef GALATEA_STUDIO_FORMAT_H
#define GALATEA_STUDIO_FORMAT_H
#include <math.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
/* Fixed little-endian binary16 studio reflection data. */
#define STUDIO_MAGIC 0x31545347u
#define STUDIO_LEVELS 7
#define STUDIO_WIDTH 256
#define STUDIO_HEIGHT 128
#define STUDIO_BRDF_SIZE 128
static inline uint16_t studio_half_bits(float value) {
  uint32_t bits;
  value = fminf(65504.f, fmaxf(0.f, value));
  memcpy(&bits, &value, sizeof(bits));
  int exponent = (int)((bits >> 23) & 255) - 127 + 15;
  uint32_t mantissa = bits & 0x7FFFFFu;
  if (exponent < -10) return 0;
  if (exponent <= 0) return (uint16_t)((((mantissa | 0x800000u) >> (1 - exponent)) + 0x1000u) >> 13);
  return (uint16_t)(((uint32_t)exponent << 10) + ((mantissa + 0x1000u) >> 13));
}
static size_t studio_data_size(void) {
  size_t size=8+STUDIO_BRDF_SIZE*STUDIO_BRDF_SIZE*8;
  for(int level=0;level<STUDIO_LEVELS;level++) size+=(STUDIO_WIDTH>>level)*(STUDIO_HEIGHT>>level)*8;
  return size;
}
static inline int studio_data_decode(unsigned char *data,size_t size) {
  if(!data || size!=studio_data_size()) return 0;
  uint32_t magic=(uint32_t)data[0] | (uint32_t)data[1]<<8 | (uint32_t)data[2]<<16 | (uint32_t)data[3]<<24;
  if(magic!=STUDIO_MAGIC || data[4]!=STUDIO_LEVELS || data[5] || data[6] || data[7]) return 0;
  uint16_t *pixels=(uint16_t *)(data+8);
  for(size_t i=0;i<(size-8)/2;i++) {
    unsigned value=data[8+i*2]|((unsigned)data[9+i*2]<<8);
    if((value&0x8000u) || (value&0x7c00u)==0x7c00u) return 0;
    pixels[i]=(uint16_t)value;
  }
  return 1;
}
#endif
