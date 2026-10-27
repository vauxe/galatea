struct Frame {
    focus: vec4<f32>, camera: vec4<f32>, projection: vec4<f32>,
    viewport: vec4<f32>, floorLight: vec4<f32>,
    key: vec4<f32>, environment: vec4<f32>, shadowCenter: vec4<f32>, studio: vec4<f32>,
}
@group(0) @binding(0) var<uniform> frame: Frame;
struct Material { diffuse: vec4<f32>, id: vec4<f32>, surface: vec4<f32>, edge: vec4<f32>, specular: vec4<f32>, ambient: vec4<f32>, maps: vec4<f32>, pbr:vec4<f32>, finish:vec4<f32>, layers:vec4<f32>, scattering:vec4<f32> }
@group(1) @binding(0) var albedo: texture_2d<f32>;
@group(1) @binding(1) var filtering: sampler;
@group(1) @binding(2) var<uniform> material: Material;
@group(1) @binding(3) var sphereMap: texture_2d<f32>;
@group(1) @binding(4) var toonMap: texture_2d<f32>;
@group(1) @binding(5) var roughnessMap:texture_2d<f32>;
@group(2) @binding(0) var shadowMap: texture_depth_2d;
@group(2) @binding(1) var shadowFiltering: sampler_comparison;
struct Vertex { @builtin(position) position: vec4<f32>, @location(0) normal: vec3<f32>, @location(1) uv: vec2<f32>, @location(2) height: f32, @location(3) world: vec3<f32> }
struct Fragment { @location(0) color: vec4<f32>, @location(1) picking: vec4<u32> }
fn light_position(world: vec3<f32>) -> vec3<f32> {
    let light = normalize(frame.key.xyz);
    let up = select(vec3(0.0,1.0,0.0), vec3(0.0,0.0,1.0), abs(light.y)>0.95);
    let right = normalize(cross(up, -light));
    let vertical = cross(-light, right);
    let relative = (world-frame.shadowCenter.xyz)/frame.shadowCenter.w;
    return vec3(dot(relative,right), dot(relative,vertical), 0.5-0.5*dot(relative,light));
}
struct ShadowVertex { @builtin(position) position: vec4<f32>, @location(0) uv: vec2<f32> }
@vertex fn shadow_vertex(@location(0) position: vec3<f32>, @location(1) normal: vec3<f32>, @location(2) uv: vec2<f32>) -> ShadowVertex {
    return ShadowVertex(vec4(light_position(position),1.0),uv);
}
@fragment fn shadow_fragment(v: ShadowVertex, @builtin(front_facing) front: bool) {
    // Stable alpha cutouts cast shadows. Fractional transmission is not modeled.
    let alpha = textureSample(albedo, filtering, v.uv).a * material.diffuse.a;
    if (!front && material.surface.x==0.0) || alpha < 0.5 { discard; }
}
fn visibility(world:vec3<f32>, normal:vec3<f32>) -> f32 {
    if frame.studio.x==0.0 || frame.environment.z==0.0 { return 1.0; }
    let texel = 1.0/f32(textureDimensions(shadowMap).x);
    let slope = 1.0-abs(dot(normal,normalize(frame.key.xyz)));
    let position = light_position(world+normal*(2.0*frame.shadowCenter.w*texel*(0.3+0.7*slope)));
    if any(abs(position.xy)>vec2(0.998)) || position.z<=0.0 || position.z>=1.0 { return 1.0; }
    let uv = position.xy*vec2(0.5,-0.5)+vec2(0.5);
    let depth = position.z-texel*0.2;
    let offset = texel*0.75;
    // Four bilinear comparisons provide a fixed, temporally stable PCF footprint.
    let value = textureSampleCompareLevel(shadowMap,shadowFiltering,uv+vec2(-offset,-offset),depth)
              + textureSampleCompareLevel(shadowMap,shadowFiltering,uv+vec2(offset,-offset),depth)
              + textureSampleCompareLevel(shadowMap,shadowFiltering,uv+vec2(-offset,offset),depth)
              + textureSampleCompareLevel(shadowMap,shadowFiltering,uv+vec2(offset,offset),depth);
    return mix(1.0,value*0.25,frame.environment.z);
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
    let directDiffuse=diffuse*diffuseCosine*frame.key.w*visible;
    let direct=directDiffuse+distribution*smith*fresnel*nl*3.14159265*frame.key.w*visible;
    let fill=diffuse_fill(diffuse,n);
    let rim=base*(1.0-material.pbr.y)*pow(1.0-clamp(nv,0.0,1.0),3.0)
            *smoothstep(-0.3,0.5,dot(n,-light))*frame.environment.y;
    var physical=direct+fill+rim;
    if material.layers.z>0.0 {
        let coatRoughness=clamp(sqrt(material.layers.w*material.layers.w+variance),0.08,1.0);
        let coatA=pow(coatRoughness,4.0);
        let coatD=coatA/(3.14159265*pow(nh*nh*(coatA-1.0)+1.0,2.0));
        let coatV=0.5/max(nl*sqrt(nv*nv*(1.0-coatA)+coatA)+nv*sqrt(nl*nl*(1.0-coatA)+coatA),0.00001);
        let coatF=material.layers.z*(0.04+0.96*pow(1.0-vh,5.0));
        let coatViewF=material.layers.z*(0.04+0.96*pow(1.0-clamp(nv,0.0,1.0),5.0));
        let coatLight=coatD*coatV*coatF*nl*3.14159265*frame.key.w*visible;
        physical=direct*(1.0-coatF)+(fill+rim)*(1.0-coatViewF)+vec3(coatLight);
    }
    // Preserve a controlled amount of the artist's baked Toon/Sphere appearance.
    return mix(physical,authored,material.finish.y);
}
fn surface_color(v: Vertex, texel: vec4<f32>, front: bool) -> vec3<f32> {
    let normal = normalize(v.normal) * select(-1.0,1.0,front);
    let light = normalize(frame.key.xyz);
    let ndl = dot(normal, light);
    let base = texel.rgb / max(texel.a, 0.00001);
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
