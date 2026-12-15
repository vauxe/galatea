struct Frame {
    focus: vec4<f32>, camera: vec4<f32>, projection: vec4<f32>, viewport: vec4<f32>,
    key: vec4<f32>, environment: vec4<f32>, shadowCenter: vec4<f32>, studio: vec4<f32>,
    head: vec4<f32>, headForward: vec4<f32>, head_up: vec4<f32>, post: vec4<f32>,
}

const FLAG_SOFTWARE = 1u;
const FLAG_OUTER_GLOW = 1u << 4u;
const FLAG_DOF = 1u << 5u;
const OUTPUT_KITTY = 3u;
const OUTPUT_SIXEL = 4u;

struct Options {
    columns:u32, rows:u32, reset:u32, mode:u32,
    color_mode:u32, backdrop_rgb:u32, foreground_rgb:u32, flags:u32,
}
@group(0) @binding(3) var<uniform> options:Options;

fn output_kind() -> u32 {
    return (options.flags >> 1u) & 7u;
}

fn source_rgb(word:u32)->vec3<f32> {
    return vec3<f32>(vec3(word&255u,(word>>8u)&255u,(word>>16u)&255u))/255.0;
}
fn srgb_to_linear(rgb:vec3<f32>)->vec3<f32> {
    return select(rgb/12.92,pow((rgb+vec3(0.055))/1.055,vec3(2.4)),rgb>vec3(0.04045));
}
fn linear_to_lab(rgb:vec3<f32>)->vec3<f32> {
    let lms=vec3(dot(rgb,vec3(0.4122214708,0.5363325363,0.0514459929)),
                 dot(rgb,vec3(0.2119034982,0.6806995451,0.1073969566)),
                 dot(rgb,vec3(0.0883024619,0.2817188376,0.6299787005)));
    let root=pow(max(lms,vec3(0.0)),vec3(1.0/3.0));
    return vec3(dot(root,vec3(0.2104542553,0.7936177850,-0.0040720468)),
                dot(root,vec3(1.9779984951,-2.4285922050,0.4505937099)),
                dot(root,vec3(0.0259040371,0.7827717662,-0.8086757660)));
}
fn lab_root(lab:vec3<f32>)->vec3<f32> {
    return vec3(dot(lab,vec3(1.0,0.3963377774,0.2158037573)),
                 dot(lab,vec3(1.0,-0.1055613458,-0.0638541728)),
                 dot(lab,vec3(1.0,-0.0894841775,-1.2914855480)));
}
fn lms_to_linear(lms:vec3<f32>)->vec3<f32> {
    return vec3(dot(lms,vec3(4.0767416621,-3.3077115913,0.2309699292)),
                dot(lms,vec3(-1.2684380046,2.6097574011,-0.3413193965)),
                dot(lms,vec3(-0.0041960863,-0.7034186147,1.7076147010)));
}
fn rgb_from_root(root:vec3<f32>)->vec3<f32> {
    return lms_to_linear(root*root*root);
}
fn lab_to_linear(lab:vec3<f32>)->vec3<f32> {
    return rgb_from_root(lab_root(lab));
}
fn encode_srgb(c:vec3<f32>)->vec3<f32> {
    let v=max(c,vec3(0.0));
    return select(v*12.92,1.055*pow(v,vec3(1.0/2.4))-vec3(0.055),v>vec3(0.0031308));
}
fn packed_linear(rgb:vec3<f32>)->u32 {
    let v=clamp(rgb,vec3(0.0),vec3(1.0));
    let srgb=encode_srgb(v);
    let c=vec3<u32>(floor(clamp(srgb,vec3(0.0),vec3(1.0))*255.0+vec3(0.5)));
    return (c.x<<16u)|(c.y<<8u)|c.z;
}
fn packed_lab(lab:vec3<f32>)->u32 { return packed_linear(lab_to_linear(lab)); }
fn unpack_linear(word:u32)->vec3<f32> { return srgb_to_linear(source_rgb(word).zyx); }
fn unpack_lab(word:u32)->vec3<f32> { return linear_to_lab(unpack_linear(word)); }
const gamut_low=-0.000001;
const gamut_high=1.000001;
fn in_gamut(rgb:vec3<f32>)->bool {
    return all(rgb>=vec3(gamut_low)) && all(rgb<=vec3(gamut_high));
}
fn lms_limit(lightness:f32,delta:f32)->f32 {
    if delta>0.0 { return (1.0-lightness)/delta; }
    if delta<0.0 { return -lightness/delta; }
    return 1e30;
}
fn add_cut(cuts:ptr<function,array<f32,8>>, count:ptr<function,u32>, extent:f32, fraction:f32) {
    if fraction>0.0 && fraction<1.0 {
        (*cuts)[*count]=fraction*extent;
        *count+=1u;
    }
}
fn outside_channel(value:f32, below:bool)->bool {
    return select(value>gamut_high,value<gamut_low,below);
}
fn gamut_linear(lab:vec3<f32>)->vec3<f32> {
    let lightness=clamp(lab.x,0.0,1.0);
    let neutral=vec3(lightness);
    let direction=lab_root(vec3(0.0,lab.yz));
    let requested=rgb_from_root(neutral+direction);
    if in_gamut(requested) { return clamp(requested,vec3(0.0),vec3(1.0)); }

    // Match GlyphFitter's outer boundary, including rays that reenter the gamut near blue.
    let extent=min(lms_limit(lightness,direction.x),min(lms_limit(lightness,direction.y),lms_limit(lightness,direction.z)));
    let endpoint=neutral+extent*direction;
    let p0=rgb_from_root(neutral);
    let p1=lms_to_linear(neutral*neutral*endpoint);
    let p2=lms_to_linear(neutral*endpoint*endpoint);
    let p3=rgb_from_root(endpoint);
    let d0=p1-p0;
    let d1=p2-p1;
    let d2=p3-p2;
    var cuts:array<f32,8>;
    cuts[1]=extent;
    var count=2u;
    for(var ch=0u;ch<3u;ch++) {
        let x=d0[ch];
        let y=d1[ch];
        let z=d2[ch];
        if min(x,min(y,z))<0.0 && max(x,max(y,z))>0.0 {
            let a=x-2.0*y+z;
            let b=2.0*(y-x);
            if a==0.0 {
                add_cut(&cuts,&count,extent,-x/b);
            } else {
                let discriminant=b*b-4.0*a*x;
                if discriminant>0.0 {
                    let root=sqrt(discriminant);
                    let q=-0.5*(b+select(root,-root,b<0.0));
                    add_cut(&cuts,&count,extent,q/a);
                    add_cut(&cuts,&count,extent,x/q);
                }
            }
        }
    }
    for(var i=1u;i<count;i++) {
        let cut=cuts[i];
        var j=i;
        while j>0u && cut<cuts[j-1u] {
            cuts[j]=cuts[j-1u];
            j--;
        }
        cuts[j]=cut;
    }
    for(var i=count-1u;i>0u;i--) {
        let start=cuts[i-1u];
        let first=rgb_from_root(neutral+direction*start);
        var end=cuts[i];
        var color=rgb_from_root(neutral+direction*end);
        for(var ch=0u;ch<3u;ch++) {
            let value=color[ch];
            if value<gamut_low || value>gamut_high {
                let below=value<gamut_low;
                if outside_channel(first[ch],below) {
                    end=start;
                    color=first;
                } else {
                    var lo=start;
                    var hi=end;
                    for(var step=0u;step<20u;step++) {
                        let mid=(lo+hi)*0.5;
                        let sample=rgb_from_root(neutral+direction*mid);
                        if outside_channel(sample[ch],below) { hi=mid; }
                        else { lo=mid; }
                    }
                    end=lo;
                    color=rgb_from_root(neutral+direction*end);
                }
            }
        }
        if in_gamut(color) {
            return clamp(select(color,requested,end>=1.0),vec3(0.0),vec3(1.0));
        }
    }
    return p0;
}

// Match CompanionEncoder's natural-lightness monochrome ramp.
fn mono_ramp(lightness:f32)->vec3<f32> {
    let paper=unpack_lab(options.backdrop_rgb);
    var ink=unpack_lab(options.foreground_rgb);
    if abs(ink.x-paper.x)<0.35 {
        ink=vec3(select(0.12,0.88,paper.x<0.5),0.0,0.0);
    }
    let low=min(paper.x,ink.x);
    let high=max(paper.x,ink.x);
    return gamut_linear(vec3(low+(high-low)*(0.06+0.88*clamp(lightness,0.0,1.0)),ink.yz*0.35));
}

// RGBA16Uint geometry from the independent single-sample pass. Neighbor taps can
// decode just reciprocal depth without evaluating the normal or sRGB transfer.
fn geometry_inv_w(g: vec4<u32>) -> f32 {
    return unpack2x16float(g.r).x;
}

fn geometry_normal(g: vec4<u32>) -> vec3<f32> {
    let oct = vec2<f32>(vec2(g.g & 255u, g.g >> 8u)) * (2.0 / 255.0) - vec2(1.0);
    let z = 1.0 - abs(oct.x) - abs(oct.y);
    let fold = select(vec2(-1.0), vec2(1.0), oct >= vec2(0.0)) * min(z, 0.0);
    return normalize(vec3(oct + fold, z));
}

fn geometry_base(g: vec4<u32>) -> vec3<f32> {
    return srgb_to_linear(source_rgb(g.b | (g.a << 16u)));
}

fn geometry_aux(g: vec4<u32>) -> u32 {
    return g.a >> 8u;
}
