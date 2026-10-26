// Resolve linear-light coverage and restrained contours before the integer matcher.
struct Frame { focus:vec4<f32>, camera:vec4<f32>, projection:vec4<f32>, viewport:vec4<f32>, floorLight:vec4<f32>,
               key:vec4<f32>, environment:vec4<f32>, shadowCenter:vec4<f32>, studio:vec4<f32> }
struct Options { columns:u32, rows:u32, reset:u32, reserved:u32 }
@group(0) @binding(0) var scene:texture_2d<f32>;
@group(0) @binding(1) var picking:texture_2d<u32>;
@group(0) @binding(3) var<uniform> options:Options;
@group(0) @binding(6) var<storage,read_write> resolved:array<vec2<u32>>;
@group(0) @binding(7) var accumulation:texture_2d<f32>;
@group(0) @binding(8) var revealage:texture_2d<f32>;
@group(0) @binding(10) var geometry:texture_2d<f32>;
@group(0) @binding(11) var<uniform> frame:Frame;
fn encode_srgb(c:vec3<f32>)->vec3<f32> {
    let v=max(c,vec3(0.0));
    return select(v*12.92,1.055*pow(v,vec3(1.0/2.4))-vec3(0.055),v>vec3(0.0031308));
}
fn display_color(c:vec3<f32>)->vec3<f32> {
    if frame.studio.x==0.0 { return c; }
    let exposed=max(c*frame.environment.w,vec3(0.0));
    let peak=max(exposed.x,max(exposed.y,exposed.z));
    // Preserve shadows and midtones. A continuous shoulder compresses HDR peaks
    // without independently clipping channels or changing their linear ratios.
    let shoulder=0.65;
    let mapped=shoulder+(1.0-shoulder)*(1.0-exp(-max(peak-shoulder,0.0)/(1.0-shoulder)));
    return exposed*select(1.0,mapped/max(peak,0.00001),peak>shoulder);
}
fn background(pos:vec2<i32>,size:vec2<i32>)->vec3<f32> {
    let p=vec2<f32>(pos);
    let dx=(p.x-f32(size.x)*0.5)*frame.viewport.z/f32(size.y);
    let dy=p.y/f32(size.y);
    let halo=max(0.0,1.0-length(vec2(dx,dy-0.4)));
    var base=vec3(0.025,0.04,0.07)+vec3(0.035,0.055,0.075)*halo;
    if frame.floorLight.z!=0.0 { base=vec3(0.105,0.065,0.12)+vec3(0.06,0.025,0.035)*halo; }
    let shadowPos=vec2((p.x-frame.floorLight.x)*frame.viewport.z/(f32(size.y)*0.19*frame.viewport.w),
                      (p.y-frame.floorLight.y)/(f32(size.y)*0.022*frame.viewport.w));
    let shadow=0.52*exp(-2.0*dot(shadowPos,shadowPos));
    let color=base*(1.0-shadow);
    return select(color/12.92,pow((color+vec3(0.055))/1.055,vec3(2.4)),color>vec3(0.04045));
}
@compute @workgroup_size(8,8) fn main(@builtin(global_invocation_id) id:vec3<u32>) {
    let pos=vec2<i32>(id.xy);
    let size=vec2<i32>(textureDimensions(scene));
    let pick=textureLoad(picking,pos,0);
    let material=pick.x&255u;
    let opaque=textureLoad(scene,pos,0);
    let acc=textureLoad(accumulation,pos,0);
    let reveal=clamp(textureLoad(revealage,pos,0).r,0.0,1.0);
    let coverage=clamp(opaque.a+(1.0-opaque.a)*(1.0-reveal),0.0,1.0);
    let foreground=mix(opaque.rgb,acc.rgb/max(acc.a,0.00001),1.0-reveal);
    // Grade the composited foreground once, before display-background composition.
    let graded=display_color(foreground/max(coverage,0.00001))*coverage;
    var rgb=encode_srgb(graded+background(pos,size)*(1.0-coverage));
    let strength=f32((pick.w>>12u)&15u)/15.0;
    if material!=0u && strength>0.0 && all(pos>vec2(0)) && all(pos<size-vec2(1)) {
        var silhouette=0.0;var internal=0.0;
        // Perspective reciprocal depth is affine across a planar triangle.
        let center=max(textureLoad(geometry,pos,0).r,0.000001);
        let directions=array<vec2<i32>,4>(vec2(-1,0),vec2(1,0),vec2(0,-1),vec2(0,1));
        for(var i=0u;i<4u;i++) {
            let direction=directions[i];
            let other=textureLoad(picking,pos+direction,0).x&255u;
            if other==0u { silhouette=1.0; }
            else if other!=material && ((pick.x>>8u)&3u)!=2u {
                let opposite=textureLoad(picking,pos-direction,0).x&255u;
                if opposite==material {
                    let neighbor=textureLoad(geometry,pos+direction,0).r;
                    let previous=textureLoad(geometry,pos-direction,0).r;
                    // Subtract the local surface slope. A coplanar material seam is not an occlusion.
                    let gap=(center-neighbor)-abs(center-previous);
                    internal=max(internal,smoothstep(center*0.004,center*0.012,gap));
                }
            }
        }
        let edge=vec3(f32((pick.w>>8u)&15u),f32((pick.w>>4u)&15u),f32(pick.w&15u))/15.0;
        let coverage=clamp(opaque.a+(1.0-opaque.a)*(1.0-reveal),0.0,1.0);
        // Avoid outlining faint transparent layers as opaque foreground surfaces.
        let amount=max(0.35*silhouette,0.18*internal*smoothstep(0.8,1.0,reveal))*strength*coverage;
        rgb=mix(rgb,edge,amount);
    }
    let c=vec3<u32>(clamp(rgb,vec3(0.0),vec3(1.0))*255.0+vec3(0.5));
    resolved[id.y*u32(size.x)+id.x]=vec2(c.x|(c.y<<8u)|(c.z<<16u)|(material<<24u),pick.y|(pick.z<<16u));
}
