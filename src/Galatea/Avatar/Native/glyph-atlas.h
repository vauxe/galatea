#ifndef GALATEA_GLYPH_ATLAS_H
#define GALATEA_GLYPH_ATLAS_H
#include <stdint.h>
#include <stdlib.h>

/* One 12-byte header (magic, count, stride), then records: cp, origin, width, height, 128 coverage bytes.
 * GPU buffer: count, then records of statistics, packed coverage, weighted rectangles, and a binary flag.
 * The input budget bounds both allocation and shader traversal, independently of repertoire. */
#define GLYPH_ATLAS_MAX_BYTES (1024u * 1024u)
#define GLYPH_ATLAS_HEADER_BYTES 12u
#define GLYPH_GPU_WORDS 293u
static uint32_t glyph_word(const unsigned char *p) {
  return (uint32_t)p[0] | (uint32_t)p[1]<<8 | (uint32_t)p[2]<<16 | (uint32_t)p[3]<<24;
}
static uint32_t *glyph_atlas_decode(const unsigned char *bytes, size_t length, size_t *gpu_bytes) {
  if (length < GLYPH_ATLAS_HEADER_BYTES || length > GLYPH_ATLAS_MAX_BYTES || glyph_word(bytes) != 0x414c5447u ||
      glyph_word(bytes+8) != 144) return NULL;
  uint32_t count=glyph_word(bytes+4);
  if (!count || GLYPH_ATLAS_HEADER_BYTES+(uint64_t)count*144u != length) return NULL;
  *gpu_bytes=(1u+(size_t)count*GLYPH_GPU_WORDS)*sizeof(uint32_t);
  uint32_t *out=calloc(1,*gpu_bytes);
  if (!out) return NULL;
  out[0]=count;
  uint32_t previous=0;
  for (uint32_t g=0;g<count;g++) {
    const unsigned char *record=bytes+GLYPH_ATLAS_HEADER_BYTES+g*144, *coverage=record+16;
    uint32_t cp=glyph_word(record);
    if (cp<=previous || cp>0x10ffff || (cp>=0xd800 && cp<=0xdfff) || cp<32 || (cp>=127 && cp<=159) ||
        glyph_word(record+4)>1 || glyph_word(record+8)!=8 || glyph_word(record+12)!=16 || (g==0 && cp!=32)) goto invalid;
    previous=cp;
    uint32_t *entry=out+1+g*GLYPH_GPU_WORDS;
    entry[0]=cp;
    entry[292]=1; /* binary */
    for (unsigned p=0;p<128;p++) {
      unsigned a=coverage[p];
      if (g==0 && a) goto invalid;
      entry[1]+=a;entry[2]+=a*a;
      entry[4+p/4]|=a<<((p%4)*8);
      if (a && a!=255) entry[292]=0;
    }
    for (unsigned y=0;y<16;y++) {
      for (unsigned x=0;x<8;) {
        unsigned value=coverage[y*8+x], start=x++;
        while (x<8 && coverage[y*8+x]==value) x++;
        if (!value) continue;
        /* Extend an equal run from the previous row. Summed-area fitting
         * remains exact, but reads each vertical rectangle only once. */
        unsigned n=0;
        for (;n<entry[3];n++) {
          uint32_t rect=entry[36+n*2];
          if (entry[37+n*2]==value && ((rect>>16)&255u)==y*9+start &&
              (rect>>24)==y*9+x) {
            entry[36+n*2]=(rect&65535u) | ((y+1)*9+start)<<16 | ((y+1)*9+x)<<24;
            break;
          }
        }
        if (n==entry[3]) {
          entry[3]++;
          entry[36+n*2]=(y*9+start) | (y*9+x)<<8 | ((y+1)*9+start)<<16 | ((y+1)*9+x)<<24;
          entry[37+n*2]=value;
        }
      }
    }
  }
  return out;
invalid:
  free(out);
  return NULL;
}
#endif
