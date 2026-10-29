/* Deterministic GGX split-sum studio reflection data. Generated only when requested.
   Algorithm reference: https://google.github.io/filament/main/filament.html#lighting/imagebasedlights */
#ifndef GALATEA_STUDIO_ENVIRONMENT_H
#define GALATEA_STUDIO_ENVIRONMENT_H
#include <math.h>
#include <stdint.h>
#include <string.h>
#define STUDIO_SAMPLES 256
#define STUDIO_PI 3.14159265358979323846f
typedef struct { float x,y,z; } StudioVector;
static StudioVector studio_v(float x,float y,float z) { return (StudioVector){x,y,z}; }
static float studio_dot(StudioVector a,StudioVector b) { return a.x*b.x+a.y*b.y+a.z*b.z; }
static StudioVector studio_cross(StudioVector a,StudioVector b) {
  return studio_v(a.y*b.z-a.z*b.y,a.z*b.x-a.x*b.z,a.x*b.y-a.y*b.x);
}
static StudioVector studio_normalize(StudioVector a) {
  float k=1.f/sqrtf(fmaxf(1e-12f,studio_dot(a,a)));return studio_v(a.x*k,a.y*k,a.z*k);
}
static float studio_radical(uint32_t bits) {
  bits=(bits<<16)|(bits>>16);
  bits=((bits&0x55555555u)<<1)|((bits&0xAAAAAAAAu)>>1);
  bits=((bits&0x33333333u)<<2)|((bits&0xCCCCCCCCu)>>2);
  bits=((bits&0x0F0F0F0Fu)<<4)|((bits&0xF0F0F0F0u)>>4);
  bits=((bits&0x00FF00FFu)<<8)|((bits&0xFF00FF00u)>>8);
  return (float)bits*2.3283064365386963e-10f;
}
static StudioVector studio_half(int sample,float roughness) {
  float alpha=roughness*roughness, u=studio_radical((uint32_t)sample);
  float z=sqrtf((1.f-u)/fmaxf(1e-8f,1.f+(alpha*alpha-1.f)*u));
  float radius=sqrtf(fmaxf(0.f,1.f-z*z)), phi=2.f*STUDIO_PI*(float)sample/STUDIO_SAMPLES;
  return studio_v(radius*cosf(phi),radius*sinf(phi),z);
}
static uint16_t studio_half_bits(float value) {
  uint32_t bits;value=fminf(65504.f,fmaxf(0.f,value));memcpy(&bits,&value,4);
  int exponent=(int)((bits>>23)&255)-127+15;uint32_t mantissa=bits&0x7FFFFFu;
  if(exponent < -10) return 0;
  if(exponent<=0) return (uint16_t)((((mantissa|0x800000u)>>(1-exponent))+0x1000u)>>13);
  return (uint16_t)(((uint32_t)exponent<<10)+((mantissa+0x1000u)>>13));
}
static float studio_panel(StudioVector direction,StudioVector center,float width,float height) {
  center=studio_normalize(center);
  StudioVector right=studio_normalize(studio_cross(studio_v(0,1,0),center));
  StudioVector up=studio_cross(center,right);
  float facing=studio_dot(direction,center);
  if(facing<=0.f) return 0.f;
  float x=fabsf(studio_dot(direction,right)/facing)/width;
  float y=fabsf(studio_dot(direction,up)/facing)/height;
  float edge=fminf(1.f,fmaxf(0.f,(1.f-fmaxf(x,y))*16.f));
  return edge*edge*(3.f-2.f*edge);
}
static StudioVector studio_radiance(StudioVector direction) {
  float key=studio_panel(direction,studio_v(0,0,1),0.45f,0.6f)*7.f;
  float strip=studio_panel(direction,studio_v(-1,0.25f,0.15f),0.16f,0.8f)*4.f;
  float fill=studio_panel(direction,studio_v(1,0.4f,0.35f),0.3f,0.55f)*2.f;
  float ambient=0.025f+0.025f*fmaxf(0.f,direction.y);
  return studio_v(ambient+key+strip*0.8f+fill,ambient+key+strip*0.9f+fill*0.94f,ambient+key+strip+fill*0.88f);
}
static void studio_prefilter(uint16_t *pixels,int width,int height,float roughness) {
  StudioVector halfs[STUDIO_SAMPLES];
  for(int i=0;i<STUDIO_SAMPLES;i++) halfs[i]=studio_half(i,roughness);
  for(int y=0;y<height;y++) for(int x=0;x<width;x++) {
    float phi=((x+0.5f)/width-0.5f)*2.f*STUDIO_PI,theta=(y+0.5f)/height*STUDIO_PI;
    StudioVector n=studio_v(sinf(theta)*sinf(phi),cosf(theta),sinf(theta)*cosf(phi));
    StudioVector color=studio_radiance(n);
    if(roughness>0.f) {
      StudioVector axis=fabsf(n.y)<0.99f?studio_v(0,1,0):studio_v(1,0,0);
      StudioVector t=studio_normalize(studio_cross(axis,n)), b=studio_cross(n,t);
      color=studio_v(0,0,0);float weight=0;
      for(int i=0;i<STUDIO_SAMPLES;i++) {
        StudioVector h=halfs[i];float cosine=2.f*h.z;
        StudioVector light=studio_v(cosine*(t.x*h.x+b.x*h.y+n.x*h.z)-n.x,
                                   cosine*(t.y*h.x+b.y*h.y+n.y*h.z)-n.y,
                                   cosine*(t.z*h.x+b.z*h.y+n.z*h.z)-n.z);
        float nl=fmaxf(0.f,studio_dot(n,light));
        if(nl>0.f) { StudioVector sample=studio_radiance(light);
          color.x+=sample.x*nl;color.y+=sample.y*nl;color.z+=sample.z*nl;weight+=nl; }
      }
      color.x/=fmaxf(weight,1e-8f);color.y/=fmaxf(weight,1e-8f);color.z/=fmaxf(weight,1e-8f);
    }
    size_t j=((size_t)y*width+x)*4;
    pixels[j]=studio_half_bits(color.x);pixels[j+1]=studio_half_bits(color.y);pixels[j+2]=studio_half_bits(color.z);pixels[j+3]=studio_half_bits(1.f);
  }
}
static void studio_brdf(uint16_t *pixels,int size) {
  for(int y=0;y<size;y++) {
    float roughness=(y+0.5f)/size,alpha=roughness*roughness,a2=alpha*alpha;
    StudioVector halfs[STUDIO_SAMPLES];
    for(int i=0;i<STUDIO_SAMPLES;i++) halfs[i]=studio_half(i,roughness);
    for(int x=0;x<size;x++) {
      float nv=(x+0.5f)/size;StudioVector view=studio_v(sqrtf(1.f-nv*nv),0,nv);
      float scale=0,bias=0;
      for(int i=0;i<STUDIO_SAMPLES;i++) {
        StudioVector h=halfs[i];float vh=fmaxf(0.f,studio_dot(view,h)),nl=2.f*vh*h.z-nv;
        if(nl>0.f) {
          float denominator=nl*sqrtf(nv*nv*(1.f-a2)+a2)+nv*sqrtf(nl*nl*(1.f-a2)+a2);
          float visibility=2.f*nl*vh/fmaxf(h.z*denominator,1e-8f);
          float fresnel=powf(1.f-vh,5.f);
          scale+=(1.f-fresnel)*visibility;bias+=fresnel*visibility;
        }
      }
      size_t j=((size_t)y*size+x)*4;
      pixels[j]=studio_half_bits(scale/STUDIO_SAMPLES);pixels[j+1]=studio_half_bits(bias/STUDIO_SAMPLES);
      pixels[j+2]=0;pixels[j+3]=studio_half_bits(1.f);
    }
  }
}
#endif
