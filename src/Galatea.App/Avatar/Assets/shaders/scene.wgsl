struct Frame {
    focus: vec4<f32>, camera: vec4<f32>, projection: vec4<f32>,
    viewport: vec4<f32>, floorLight: vec4<f32>,
    key: vec4<f32>, environment: vec4<f32>, shadowCenter: vec4<f32>, studio: vec4<f32>,
}
@group(0) @binding(0) var<uniform> frame: Frame;
struct Material { diffuse: vec4<f32>, id: vec4<f32>, surface: vec4<f32>, edge: vec4<f32>, specular: vec4<f32>, ambient: vec4<f32>, maps: vec4<f32>, pbr:vec4<f32>, finish:vec4<f32>, layers:vec4<f32>, paint:vec4<f32>, shade:vec4<f32>, band:vec4<f32> }
@group(1) @binding(0) var albedo: texture_2d<f32>;
@group(1) @binding(1) var filtering: sampler;
@group(1) @binding(2) var<uniform> material: Material;
@group(1) @binding(3) var sphereMap: texture_2d<f32>;
@group(1) @binding(4) var toonMap: texture_2d<f32>;
@group(1) @binding(5) var roughnessMap:texture_2d<f32>;
@group(2) @binding(0) var shadowMap: texture_depth_2d_array;
@group(2) @binding(1) var shadowFiltering: sampler_comparison;
@group(2) @binding(2) var studioEnvironment:texture_2d<f32>;
@group(2) @binding(3) var environmentFiltering:sampler;
@group(2) @binding(4) var studioBrdf:texture_2d<f32>;
// The shadow pass also packs 24-bit depth into RGBA8 for portable raw blocker reads.
@group(2) @binding(5) var shadowDepth:texture_2d<f32>;
struct Vertex { @builtin(position) position: vec4<f32>, @location(0) normal: vec3<f32>, @location(1) uv: vec2<f32>, @location(2) height: f32, @location(3) world: vec3<f32> }
struct Fragment { @location(0) color: vec4<f32>, @location(1) picking: vec4<u32> }
fn light_position_at(world: vec3<f32>, light:vec3<f32>) -> vec3<f32> {
    let up = select(vec3(0.0,1.0,0.0), vec3(0.0,0.0,1.0), abs(light.y)>0.95);
    let right = normalize(cross(up, -light));
    let vertical = cross(-light, right);
    let relative = (world-frame.shadowCenter.xyz)/frame.shadowCenter.w;
    return vec3(dot(relative,right), dot(relative,vertical), 0.5-0.5*dot(relative,light));
}
fn light_position(world:vec3<f32>)->vec3<f32> { return light_position_at(world,normalize(frame.key.xyz)); }
const emitter8=array<vec2<f32>,8>(vec2(0.25000000,0.00000000), vec2(-0.31929009,0.29249588), vec2(0.04887247,-0.55687654), vec2(0.40244448,0.52491756), vec2(-0.73853511,-0.13063646), vec2(0.69960493,-0.44503139), vec2(-0.23400416,0.87048380), vec2(-0.44627131,-0.85926825));
const emitter16=array<vec2<f32>,16>(vec2(0.17677670,0.00000000), vec2(-0.22577219,0.20682582), vec2(0.03455805,-0.39377118), vec2(0.28457122,0.37117276), vec2(-0.52222319,-0.09237393), vec2(0.49469539,-0.31468471), vec2(-0.16546593,0.61552500), vec2(-0.31556147,-0.60759440), vec2(0.68464216,0.25003022), vec2(-0.71225609,0.29400896), vec2(0.34335450,-0.73372862), vec2(0.25373024,0.80893199), vec2(-0.76474589,-0.44318588), vec2(0.89713398,-0.19723239), vec2(-0.54750690,0.77877223), vec2(-0.12648677,-0.97608970));
fn source_direction(sample:u32)->vec3<f32> {
    let axis=normalize(frame.key.xyz);
    if frame.studio.w==0.0 { return axis; }
    let reference=select(vec3(0.0,1.0,0.0),vec3(0.0,0.0,1.0),abs(axis.y)>0.95);
    let right=normalize(cross(reference,axis));let up=cross(axis,right);
    var offset=emitter16[min(sample,15u)];
    if frame.studio.w==8.0 { offset=emitter8[min(sample,7u)]; }
    return normalize(axis+tan(frame.studio.z)*(right*offset.x+up*offset.y));
}
struct ShadowVertex { @builtin(position) position: vec4<f32>, @location(0) uv: vec2<f32> }
@vertex fn shadow_vertex(@location(0) position: vec3<f32>, @location(1) normal: vec3<f32>, @location(2) uv: vec2<f32>, @builtin(instance_index) sample:u32) -> ShadowVertex {
    return ShadowVertex(vec4(light_position_at(position,source_direction(sample)),1.0),uv);
}
fn shadow_alpha(v:ShadowVertex,front:bool) {
    // Stable alpha cutouts cast shadows. Fractional transmission is not modeled.
    let alpha = textureSample(albedo, filtering, v.uv).a * material.diffuse.a;
    if (!front && material.surface.x==0.0) || alpha < 0.5 { discard; }
}
@fragment fn shadow_fragment(v:ShadowVertex,@builtin(front_facing) front:bool) {
    shadow_alpha(v,front);
}
@fragment fn shadow_depth_fragment(v:ShadowVertex,@builtin(front_facing) front:bool) -> @location(0) vec4<f32> {
    shadow_alpha(v,front);
    let depth=u32(clamp(v.position.z,0.0,1.0)*16777215.0);
    return vec4(vec3<f32>(vec3(depth&255u,(depth>>8u)&255u,(depth>>16u)&255u))/255.0,1.0);
}
// Each layer projects the actual receiver from a sampled emitter direction.
// No blocker-distance estimate or wide receiver-plane extrapolation is required.
fn area_visibility(world:vec3<f32>,normal:vec3<f32>)->f32 {
    let plane=cross(dpdx(world),dpdy(world));
    let geometric=plane*inverseSqrt(max(dot(plane,plane),1e-20));
    let oriented=geometric*select(-1.0,1.0,dot(geometric,normal)>=0.0);
    let texel=1.0/f32(textureDimensions(shadowMap).x);
    var visible=0.0;
    for(var sample=0u;sample<u32(frame.studio.w);sample++) {
        let light=source_direction(sample);
        let projected=light_position_at(world,light);
        let receiver=vec3(projected.xy*vec2(0.5,-0.5)+vec2(0.5),projected.z);
        let dx=dpdx(receiver);let dy=dpdy(receiver);
        let determinant=dx.x*dy.y-dx.y*dy.x;
        let inverse=select(0.0,1.0/select(1.0,determinant,abs(determinant)>1e-12),abs(determinant)>1e-12);
        let gradient=clamp(vec2(dy.y*dx.z-dx.y*dy.z,dx.x*dy.z-dy.x*dx.z)*inverse,vec2(-8.0),vec2(8.0));
        let position=light_position_at(world+oriented*(2.0*frame.shadowCenter.w*texel*0.1),light);
        let depth=position.z-texel*0.1;
        let uv=position.xy*vec2(0.5,-0.5)+vec2(0.5);
        if any(abs(position.xy)>vec2(0.998)) || position.z<=0.0 || position.z>=1.0 { visible+=1.0; }
        else {
            // A texel-center lookup needs only the local plane correction, not a wide slope bias.
            let center=(floor(uv/texel)+vec2(0.5))*texel;
            visible+=textureSampleCompareLevel(shadowMap,shadowFiltering,center,i32(sample),depth+dot(gradient,center-uv));
        }
    }
    return mix(1.0,visible/frame.studio.w,frame.environment.z);
}
fn visibility(world:vec3<f32>, normal:vec3<f32>) -> f32 {
    if frame.studio.w>0.0 && frame.environment.z>0.0 { return area_visibility(world,normal); }
    // Use the rasterized plane for offsetting, not the interpolated shading normal.
    // Smooth normals can point into neighboring faces and create triangular self-shadows.
    let plane=cross(dpdx(world),dpdy(world));
    let geometric=plane*inverseSqrt(max(dot(plane,plane),1e-20));
    let oriented=geometric*select(-1.0,1.0,dot(geometric,normal)>=0.0);
    let projected=light_position(world);
    let receiver=vec3(projected.xy*vec2(0.5,-0.5)+vec2(0.5),projected.z);
    let dx=dpdx(receiver);let dy=dpdy(receiver);
    let determinant=dx.x*dy.y-dx.y*dy.x;
    let inverse=select(0.0,1.0/select(1.0,determinant,abs(determinant)>1e-12),abs(determinant)>1e-12);
    let gradient=clamp(vec2(dy.y*dx.z-dx.y*dy.z,dx.x*dy.z-dy.x*dx.z)*inverse,vec2(-8.0),vec2(8.0));
    if frame.studio.x==0.0 || frame.environment.z==0.0 { return 1.0; }
    let texel = 1.0/f32(textureDimensions(shadowMap).x);
    let slope = 1.0-abs(dot(oriented,normalize(frame.key.xyz)));
    let position = light_position(world+oriented*(2.0*frame.shadowCenter.w*texel*(0.3+0.7*slope)));
    if any(abs(position.xy)>vec2(0.998)) || position.z<=0.0 || position.z>=1.0 { return 1.0; }
    let uv = position.xy*vec2(0.5,-0.5)+vec2(0.5);
    let depth = position.z-texel*(0.2+0.5*(abs(gradient.x)+abs(gradient.y)));
    if frame.studio.z>0.0 {
        // Directional PCSS: blocker distance times the emitter's angular radius.
        // Fixed light-space samples avoid frame-randomized grain and temporal trails.
        let searchRadius=min(64.0*texel,tan(frame.studio.z)*0.12);
        let size=vec2<i32>(textureDimensions(shadowDepth));
        var separation=0.0;var blockers=0.0;
        for(var y=-2;y<=2;y++) { for(var x=-2;x<=2;x++) {
            let offset=vec2(f32(x),f32(y))*searchRadius*0.5;
            let sampleUv=uv+offset;
            if all(sampleUv>vec2(0.0)) && all(sampleUv<vec2(1.0)) {
                let pixel=clamp(vec2<i32>(sampleUv*vec2<f32>(size)),vec2(0),size-vec2(1));
                let packed=textureLoad(shadowDepth,pixel,0).rgb;
                let stored=dot(packed,vec3(255.0,65280.0,16711680.0))/16777215.0;
                // Compare the receiver plane at the center of the texel actually read.
                let tapOffset=(vec2<f32>(pixel)+vec2(0.5))/vec2<f32>(size)-uv;
                let receiverDepth=depth+dot(gradient,tapOffset);
                if stored<receiverDepth-texel*0.5 {
                    separation+=receiverDepth-stored;blockers+=1.0;
                }
            }
        } }
        if blockers==0.0 { return 1.0; }
        let radius=clamp(tan(frame.studio.z)*separation/blockers,texel*1.5,texel*32.0);
        var value=0.0;
        for(var y=-2;y<=2;y++) { for(var x=-2;x<=2;x++) {
            let offset=vec2(f32(x),f32(y))*radius*0.5;
            let weight=f32((3-abs(x))*(3-abs(y)));
            value+=weight*textureSampleCompareLevel(shadowMap,shadowFiltering,uv+offset,0,depth+dot(gradient,offset));
        } }
        return mix(1.0,value/81.0,frame.environment.z);
    }
    // Fixed tent filtering is deterministic. Each tap follows the receiver plane.
    var value=0.0;
    for(var y=-1;y<=1;y++) {
        for(var x=-1;x<=1;x++) {
            let offset=vec2(f32(x),f32(y))*texel*1.5;
            let weight=f32((2-abs(x))*(2-abs(y)));
            value+=weight*textureSampleCompareLevel(shadowMap,shadowFiltering,uv+offset,0,depth+dot(gradient,offset));
        }
    }
    return mix(1.0,value/16.0,frame.environment.z);
}
@vertex fn scene_vertex(@location(0) position: vec3<f32>, @location(1) normal: vec3<f32>, @location(2) uv: vec2<f32>) -> Vertex {
    let v = position - frame.focus.xyz;
    let x = frame.camera.x*v.x + frame.camera.y*v.z;
    let z = -frame.camera.y*v.x + frame.camera.x*v.z;
    let y = frame.camera.z*v.y - frame.camera.w*z;
    let depth = frame.camera.w*v.y + frame.camera.z*z + frame.projection.x;
    let far = frame.projection.z;
    let clipZ = far/(far-0.1)*depth - 0.1*far/(far-0.1);
    return Vertex(vec4(x*frame.projection.y, y*3.14, clipZ, depth), normal, uv, position.y, position);
}
fn decode_srgb(c: vec3<f32>) -> vec3<f32> {
    return select(c / 12.92, pow((c + vec3(0.055)) / 1.055, vec3(2.4)), c > vec3(0.04045));
}
fn diffuse_color(base:vec3<f32>,vh:f32)->vec3<f32> {
    let f0=mix(vec3(material.pbr.z),base,material.pbr.y);
    let fresnel=f0+(vec3(1.0)-f0)*pow(1.0-vh,5.0);
    return base*(1.0-material.pbr.y)*(vec3(1.0)-fresnel);
}
fn diffuse_fill(diffuse:vec3<f32>,normal:vec3<f32>)->vec3<f32> {
    let hemisphere=mix(vec3(0.72,0.79,1.0),vec3(1.0,0.96,0.87),normal.y*0.5+0.5);
    return diffuse*hemisphere*frame.environment.x;
}
fn studio_reflection(normal:vec3<f32>,view:vec3<f32>,roughness:f32,f0:vec3<f32>)->vec3<f32> {
    if frame.studio.y==0.0 { return vec3(0.0); }
    let axis=normalize(frame.key.xyz);
    let reference=select(vec3(0.0,1.0,0.0),vec3(0.0,0.0,1.0),abs(axis.y)>0.95);
    let right=normalize(cross(reference,axis));let up=cross(axis,right);
    let reflected=reflect(-view,normal);
    let direction=vec3(dot(reflected,right),dot(reflected,up),dot(reflected,axis));
    let uv=vec2(atan2(direction.x,direction.z)/6.2831853+0.5,acos(clamp(direction.y,-1.0,1.0))/3.14159265);
    let level=roughness*f32(textureNumLevels(studioEnvironment)-1u);
    let radiance=textureSampleLevel(studioEnvironment,environmentFiltering,uv,level).rgb;
    let nv=clamp(dot(normal,view),0.00390625,0.99609375);
    let brdf=textureSampleLevel(studioBrdf,filtering,vec2(nv,clamp(roughness,0.00390625,0.99609375)),0.0).rg;
    return radiance*(f0*brdf.x+vec3(brdf.y))*frame.studio.y;
}
fn studio_surface(normal:vec3<f32>,view:vec3<f32>,light:vec3<f32>,base:vec3<f32>,authored:vec3<f32>,visible:f32,world:vec3<f32>,uv:vec2<f32>)->vec3<f32> {
    let n=normal;
    let sum=view+light;
    let halfVector=sum*inverseSqrt(max(dot(sum,sum),0.000001));
    let nv=max(dot(n,view),0.0001);
    let nl=max(dot(n,light),0.0);
    let nh=max(dot(n,halfVector),0.0);
    let vh=max(dot(view,halfVector),0.0);
    let dx=dpdx(n);let dy=dpdy(n);
    let variance=min(0.2,0.5*(dot(dx,dx)+dot(dy,dy)));
    var surfaceRoughness=material.pbr.x;
    if material.maps.w>0.0 { surfaceRoughness=clamp(textureSample(roughnessMap,filtering,uv).r,0.08,1.0); }
    let roughness=clamp(sqrt(surfaceRoughness*surfaceRoughness+variance),0.08,1.0);
    let alpha=roughness*roughness;let a2=alpha*alpha;
    let denominator=nh*nh*(a2-1.0)+1.0;
    var distribution=a2/(3.14159265*denominator*denominator);
    var smith=0.5/max(nl*sqrt(nv*nv*(1.0-a2)+a2)+nv*sqrt(nl*nl*(1.0-a2)+a2),0.00001);
    // Derivatives track the deformed surface and its authored UV orientation.
    let pu=dpdx(world);let pv=dpdy(world);let u=dpdx(uv);let v=dpdy(uv);
    let determinant=u.x*v.y-u.y*v.x;
    let candidate=(pu*v.y-pv*u.y)*select(-1.0,1.0,determinant>=0.0);
    let projected=candidate-n*dot(n,candidate);
    let valid=abs(determinant)>max(1e-20,1e-4*length(u)*length(v)) && dot(projected,projected)>1e-20;
    let tangent=projected*inverseSqrt(max(dot(projected,projected),1e-20));
    let bitangent=cross(n,tangent);
    let t=tangent*cos(material.layers.y)+bitangent*sin(material.layers.y);
    let b=cross(n,t);
    let anisotropy=select(0.0,material.layers.x,valid);
    if anisotropy>0.0 {
        let aspect=sqrt(1.0-0.9*anisotropy);
        let at=alpha/aspect;let ab=alpha*aspect;
        let h=vec3(dot(t,halfVector)/at,dot(b,halfVector)/ab,nh);
        distribution=1.0/(3.14159265*at*ab*max(pow(dot(h,h),2.0),1e-12));
        let lambdaV=length(vec3(at*dot(t,view),ab*dot(b,view),nv));
        let lambdaL=length(vec3(at*dot(t,light),ab*dot(b,light),nl));
        smith=0.5/max(nl*lambdaV+nv*lambdaL,0.00001);
    }
    let f0=mix(vec3(material.pbr.z),base,material.pbr.y);
    let fresnel=f0+(vec3(1.0)-f0)*pow(1.0-vh,5.0);
    let diffuse=diffuse_color(base,vh);
    // Wrapped diffuse is an inexpensive artistic skin approximation, not SSS.
    let wrap=material.pbr.w;
    let diffuseCosine=max(0.0,(dot(n,light)+wrap)/(1.0+wrap));
    var diffuseResponse=vec3(diffuseCosine);
    if material.shade.w>0.0 {
        // Explicit artist control of shape shading; physical occluders still attenuate the key.
        // Derivative filtering keeps even a zero-width band finite at grazing boundaries.
        let coordinate=dot(n,light)+material.band.x;
        let width=max(material.band.y,max(0.5*fwidth(coordinate),0.0001));
        let lit=smoothstep(-width,width,coordinate);
        let toonResponse=mix(material.shade.rgb,vec3(1.0),lit);
        diffuseResponse=mix(diffuseResponse,toonResponse,material.shade.w);
    }
    let directDiffuse=diffuse*diffuseResponse*frame.key.w*visible;
    let direct=directDiffuse+distribution*smith*fresnel*nl*3.14159265*frame.key.w*visible;
    let fill=diffuse_fill(diffuse,n);
    let rim=base*(1.0-material.pbr.y)*pow(1.0-clamp(nv,0.0,1.0),3.0)
            *smoothstep(-0.3,0.5,dot(n,-light))*frame.environment.y;
    let reflected=studio_reflection(n,view,roughness,f0);
    var physical=direct+fill+rim+reflected;
    if material.layers.z>0.0 {
        let coatRoughness=clamp(sqrt(material.layers.w*material.layers.w+variance),0.08,1.0);
        let coatA=pow(coatRoughness,4.0);
        let coatD=coatA/(3.14159265*pow(nh*nh*(coatA-1.0)+1.0,2.0));
        let coatV=0.5/max(nl*sqrt(nv*nv*(1.0-coatA)+coatA)+nv*sqrt(nl*nl*(1.0-coatA)+coatA),0.00001);
        let coatF=material.layers.z*(0.04+0.96*pow(1.0-vh,5.0));
        let coatViewF=material.layers.z*(0.04+0.96*pow(1.0-clamp(nv,0.0,1.0),5.0));
        let coatLight=coatD*coatV*coatF*nl*3.14159265*frame.key.w*visible;
        let coatReflection=studio_reflection(n,view,coatRoughness,vec3(0.04))*material.layers.z;
        physical=direct*(1.0-coatF)+(fill+rim+reflected)*(1.0-coatViewF)+vec3(coatLight)+coatReflection;
    }
    // Preserve a controlled amount of the artist's baked Toon/Sphere appearance.
    return mix(physical,authored,material.finish.y);
}
fn surface_color(v: Vertex, texel: vec4<f32>, front: bool) -> vec3<f32> {
    let normal = normalize(v.normal) * select(-1.0,1.0,front);
    let light = normalize(frame.key.xyz);
    let ndl = dot(normal, light);
    // Pigment replaces baked RGB lighting in linear space; alpha remains authored.
    let base = mix(texel.rgb / max(texel.a, 0.00001),decode_srgb(material.paint.rgb),material.paint.w);
    let forward = vec3(-frame.camera.y*frame.camera.z, frame.camera.w, frame.camera.x*frame.camera.z);
    let eye = frame.focus.xyz - forward*frame.projection.x;
    let halfSum=light+normalize(eye-v.world);
    let halfDirection=halfSum*inverseSqrt(max(dot(halfSum,halfSum),0.000001));
    var rgb: vec3<f32>;
    // Author-provided color ramps, with top-row light and bottom-row shade.
    rgb = base * clamp(material.diffuse.rgb + material.ambient.rgb, vec3(0.0), vec3(1.0));
    if material.maps.y != 0.0 {
        let viewX = frame.camera.x*normal.x + frame.camera.y*normal.z;
        let viewZ = -frame.camera.y*normal.x + frame.camera.x*normal.z;
        let viewY = frame.camera.z*normal.y - frame.camera.w*viewZ;
        let sphere = textureSample(sphereMap, filtering, vec2(viewX*0.5+0.5,0.5-viewY*0.5)).rgb;
        if material.maps.y == 1.0 { rgb *= sphere; } else { rgb += sphere; }
    }
    if material.maps.z != 0.0 {
        let toon = textureSample(toonMap, filtering, vec2(0.5,1.0-clamp(ndl+0.5,0.0,1.0))).rgb;
        rgb *= toon;
    }
    if material.specular.w > 0.0 && any(material.specular.rgb > vec3(0.0)) {
        // Screen-space normal variance widens unresolved highlights; preserve lobe energy approximately.
        let dx=dpdx(normal); let dy=dpdy(normal);
        let variance=min(0.25,0.5*(dot(dx,dx)+dot(dy,dy)));
        let power=material.specular.w;
        let filteredPower=1.0/(1.0/power+variance);
        let energy=(filteredPower+2.0)/(power+2.0);
        rgb += material.specular.rgb * energy * pow(max(dot(normal,halfDirection),0.0),filteredPower);
    }
    if frame.studio.x!=0.0 {
        let visible = visibility(v.world,normal);
        let key = frame.key.w*mix(0.25,1.0,smoothstep(-0.2,0.8,ndl))*visible;
        let hemisphere = mix(vec3(0.82,0.86,1.0),vec3(1.0,0.98,0.94),normal.y*0.5+0.5);
        let view = normalize(eye-v.world);
        let rim = pow(1.0-clamp(dot(normal,view),0.0,1.0),3.0)
                * smoothstep(-0.3,0.5,dot(normal,-light))*frame.environment.y;
        // Diffuse fill and a broad rim preserve the authored albedo. No invented specular material.
        let authored=rgb;
        rgb = rgb*(hemisphere*frame.environment.x+vec3(key))+base*rim;
        if material.finish.z!=0.0 {
            rgb=studio_surface(normal,view,light,base*material.diffuse.rgb,authored,visible,v.world,v.uv);
        }
    }
    if frame.floorLight.z != 0.0 { rgb *= vec3(1.12,0.84,0.89); }
    return rgb;
}
fn pick_value(v: Vertex) -> vec4<u32> {
    // 4 bits per outline component; the model's material controls the silhouette.
    let edge = vec4<u32>(clamp(material.edge, vec4(0.0), vec4(1.0))*15.0+vec4(0.5));
    let packed = (edge.x<<12u)|(edge.y<<8u)|(edge.z<<4u)|edge.w;
    return vec4(u32(material.id.x)+1u,bitcast<u32>(v.height)&65535u,bitcast<u32>(v.height)>>16u,packed);
}
@fragment fn scene_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let texel = textureSample(albedo, filtering, v.uv);
    let alpha = texel.a * material.diffuse.a;
    let rgb = surface_color(v, texel, front);
    if (!front && material.surface.x==0.0) || alpha < 0.995 { discard; }
    return vec4(rgb,1.0);
}
struct Transparent { @location(0) accumulation: vec4<f32>, @location(1) revealage: f32 }
@fragment fn translucent_fragment(v: Vertex, @builtin(front_facing) front: bool) -> Transparent {
    let texel = textureSample(albedo, filtering, v.uv);
    let alpha = texel.a * material.diffuse.a;
    let rgb = surface_color(v, texel, front);
    if (!front && material.surface.x==0.0) || alpha <= 0.00392 || alpha >= 0.995 { discard; }
    // Bounded weighted blending: accumulation is commutative, depth is read-only.
    let distance = 1.0 / max(v.position.w, 0.00001);
    let weight = clamp((0.1+alpha*alpha)*8.0/(1.0+distance*0.1),0.1,8.0);
    return Transparent(vec4(rgb*alpha,alpha)*weight,alpha);
}
@fragment fn picking_fragment(v: Vertex, @builtin(front_facing) front: bool) -> Fragment {
    let texel=textureSample(albedo,filtering,v.uv);
    let alpha = texel.a * material.diffuse.a;
    if (!front && material.surface.x==0.0) || alpha <= 0.15 { discard; }
    return Fragment(vec4(v.position.w,0.0,0.0,0.0),pick_value(v));
}
