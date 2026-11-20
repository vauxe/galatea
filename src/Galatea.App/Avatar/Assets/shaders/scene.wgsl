struct Frame {
    focus: vec4<f32>, camera: vec4<f32>, projection: vec4<f32>,
    viewport: vec4<f32>, floorLight: vec4<f32>,
    key: vec4<f32>, environment: vec4<f32>, shadowCenter: vec4<f32>, studio: vec4<f32>,
    head: vec4<f32>, headForward: vec4<f32>, post: vec4<f32>,
}
@group(0) @binding(0) var<uniform> frame: Frame;
struct Material {
    diffuse: vec4<f32>, id: vec4<f32>, surface: vec4<f32>, edge: vec4<f32>,
    specular: vec4<f32>, ambient: vec4<f32>, maps: vec4<f32>,
    pbr: vec4<f32>, finish: vec4<f32>, layers: vec4<f32>, paint: vec4<f32>,
    shade: vec4<f32>, band: vec4<f32>, sss: vec4<f32>, sheenTint: vec4<f32>,
    morphMul: vec4<f32>, morphAdd: vec4<f32>,
}
@group(1) @binding(0) var albedo: texture_2d<f32>;
@group(1) @binding(1) var filtering: sampler;
@group(1) @binding(2) var<uniform> material: Material;
@group(1) @binding(3) var sphereMap: texture_2d<f32>;
@group(1) @binding(4) var toonMap: texture_2d<f32>;
@group(1) @binding(5) var roughnessMap: texture_2d<f32>;
@group(1) @binding(6) var normalMap: texture_2d<f32>;
@group(1) @binding(7) var sdfMap: texture_2d<f32>;
@group(2) @binding(0) var shadowMap: texture_depth_2d_array;
@group(2) @binding(1) var shadowFiltering: sampler_comparison;
@group(2) @binding(2) var studioEnvironment: texture_2d<f32>;
@group(2) @binding(3) var environmentFiltering: sampler;
@group(2) @binding(4) var studioBrdf: texture_2d<f32>;
// The shadow pass also packs 24-bit depth into RGBA8 for portable raw blocker reads.
@group(2) @binding(5) var shadowDepth: texture_2d<f32>;

struct Vertex { @builtin(position) position: vec4<f32>, @location(0) normal: vec3<f32>, @location(1) uv: vec2<f32>, @location(2) height: f32, @location(3) world: vec3<f32> }
struct OutlineVertex { @builtin(position) position: vec4<f32>, @location(0) uv: vec2<f32> }
struct Fragment { @location(0) color: vec4<f32>, @location(1) picking: vec4<u32> }

struct Derivatives {
    worldDx: vec3<f32>,
    worldDy: vec3<f32>,
    uvDx: vec2<f32>,
    uvDy: vec2<f32>,
    normalDx: vec3<f32>,
    normalDy: vec3<f32>,
    projDx: vec3<f32>,
    projDy: vec3<f32>,
}

fn light_position_at(world: vec3<f32>, light: vec3<f32>) -> vec3<f32> {
    let up = select(vec3(0.0, 1.0, 0.0), vec3(0.0, 0.0, 1.0), abs(light.y) > 0.95);
    let right = normalize(cross(up, -light));
    let vertical = cross(-light, right);
    let relative = (world - frame.shadowCenter.xyz) / frame.shadowCenter.w;
    return vec3(dot(relative, right), dot(relative, vertical), 0.5 - 0.5 * dot(relative, light));
}
fn light_position(world: vec3<f32>) -> vec3<f32> { return light_position_at(world, normalize(frame.key.xyz)); }

const emitter8 = array<vec2<f32>, 8>(
    vec2(0.25000000, 0.00000000), vec2(-0.31929009, 0.29249588),
    vec2(0.04887247, -0.55687654), vec2(0.40244448, 0.52491756),
    vec2(-0.73853511, -0.13063646), vec2(0.69960493, -0.44503139),
    vec2(-0.23400416, 0.87048380), vec2(-0.44627131, -0.85926825)
);
// Deterministic golden-angle Vogel disk shared by multi-emitter shadows and single-map PCSS.
const vogel16 = array<vec2<f32>, 16>(
    vec2(0.17677670, 0.00000000), vec2(-0.22577219, 0.20682582),
    vec2(0.03455805, -0.39377118), vec2(0.28457122, 0.37117276),
    vec2(-0.52222319, -0.09237393), vec2(0.49469539, -0.31468471),
    vec2(-0.16546593, 0.61552500), vec2(-0.31556147, -0.60759440),
    vec2(0.68464216, 0.25003022), vec2(-0.71225609, 0.29400896),
    vec2(0.34335450, -0.73372862), vec2(0.25373024, 0.80893199),
    vec2(-0.76474589, -0.44318588), vec2(0.89713398, -0.19723239),
    vec2(-0.54750690, 0.77877223), vec2(-0.12648677, -0.97608970)
);

fn safe_unit(v: vec3<f32>, fallback: vec3<f32>) -> vec3<f32> {
    let len2 = dot(v, v);
    return select(fallback, v * inverseSqrt(len2), len2 > 1e-12);
}

fn source_direction(sample: u32) -> vec3<f32> {
    let axis = normalize(frame.key.xyz);
    if frame.studio.w == 0.0 { return axis; }
    let reference = select(vec3(0.0, 1.0, 0.0), vec3(0.0, 0.0, 1.0), abs(axis.y) > 0.95);
    let right = normalize(cross(reference, axis));
    let up = cross(axis, right);
    var offset = vogel16[min(sample, 15u)];
    if frame.studio.w == 8.0 { offset = emitter8[min(sample, 7u)]; }
    return normalize(axis + tan(frame.studio.z) * (right * offset.x + up * offset.y));
}

struct ShadowVertex { @builtin(position) position: vec4<f32>, @location(0) uv: vec2<f32> }
@vertex fn shadow_vertex(@location(0) position: vec3<f32>, @location(1) normal: vec3<f32>, @location(2) uv: vec2<f32>, @builtin(instance_index) sample: u32) -> ShadowVertex {
    return ShadowVertex(vec4(light_position_at(position, source_direction(sample)), 1.0), uv);
}

fn effective_alpha(texAlpha: f32) -> f32 {
    return clamp(texAlpha * material.morphMul.w + material.morphAdd.w, 0.0, 1.0);
}

fn shadow_alpha(v: ShadowVertex, front: bool) {
    let alpha = effective_alpha(textureSample(albedo, filtering, v.uv).a);
    if (!front && material.surface.x == 0.0) || alpha < 0.5 { discard; }
}
@fragment fn shadow_fragment(v: ShadowVertex, @builtin(front_facing) front: bool) {
    shadow_alpha(v, front);
}
@fragment fn shadow_opaque_fragment(_v: ShadowVertex) {
}
@fragment fn shadow_depth_fragment(v: ShadowVertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    shadow_alpha(v, front);
    let depth = u32(clamp(v.position.z, 0.0, 1.0) * 16777215.0);
    return vec4(vec3<f32>(vec3(depth & 255u, (depth >> 8u) & 255u, (depth >> 16u) & 255u)) / 255.0, 1.0);
}
@fragment fn shadow_opaque_depth_fragment(v: ShadowVertex) -> @location(0) vec4<f32> {
    let depth = u32(clamp(v.position.z, 0.0, 1.0) * 16777215.0);
    return vec4(vec3<f32>(vec3(depth & 255u, (depth >> 8u) & 255u, (depth >> 16u) & 255u)) / 255.0, 1.0);
}

fn plane_gradient(dx: vec3<f32>, dy: vec3<f32>) -> vec2<f32> {
    let determinant = dx.x * dy.y - dx.y * dy.x;
    let inverse = select(0.0, 1.0 / select(1.0, determinant, abs(determinant) > 1e-12), abs(determinant) > 1e-12);
    return clamp(vec2(dy.y * dx.z - dx.y * dy.z, dx.x * dy.z - dy.x * dx.z) * inverse, vec2(-8.0), vec2(8.0));
}

fn area_visibility(world: vec3<f32>, normal: vec3<f32>, d: Derivatives) -> f32 {
    let plane = cross(d.worldDx, d.worldDy);
    let geometric = plane * inverseSqrt(max(dot(plane, plane), 1e-20));
    let oriented = geometric * select(-1.0, 1.0, dot(geometric, normal) >= 0.0);
    let texel = 1.0 / f32(textureDimensions(shadowMap).x);
    var visible = 0.0;
    for (var sample = 0u; sample < u32(frame.studio.w); sample++) {
        let light = source_direction(sample);
        let p0 = light_position_at(world, light);
        let pX = light_position_at(world + d.worldDx, light) - p0;
        let pY = light_position_at(world + d.worldDy, light) - p0;
        let rX = vec3(pX.xy * vec2(0.5, -0.5), pX.z);
        let rY = vec3(pY.xy * vec2(0.5, -0.5), pY.z);
        let gradient = plane_gradient(rX, rY);
        let position = light_position_at(world + oriented * (2.0 * frame.shadowCenter.w * texel * 0.1), light);
        let depth = position.z - texel * 0.1;
        let uv = position.xy * vec2(0.5, -0.5) + vec2(0.5);
        if any(abs(position.xy) > vec2(0.998)) || position.z <= 0.0 || position.z >= 1.0 {
            visible += 1.0;
        } else {
            let center = (floor(uv / texel) + vec2(0.5)) * texel;
            visible += textureSampleCompareLevel(shadowMap, shadowFiltering, center, i32(sample), depth + dot(gradient, center - uv));
        }
    }
    let shadowWeight = frame.environment.z * material.id.w;
    return mix(1.0, visible / frame.studio.w, shadowWeight);
}

fn visibility(world: vec3<f32>, normal: vec3<f32>, d: Derivatives) -> f32 {
    let shadowWeight = frame.environment.z * material.id.w;
    if frame.studio.x == 0.0 || shadowWeight == 0.0 { return 1.0; }
    if frame.studio.w > 0.0 { return area_visibility(world, normal, d); }
    let plane = cross(d.worldDx, d.worldDy);
    let geometric = plane * inverseSqrt(max(dot(plane, plane), 1e-20));
    let oriented = geometric * select(-1.0, 1.0, dot(geometric, normal) >= 0.0);
    let gradient = plane_gradient(d.projDx, d.projDy);
    let texel = 1.0 / f32(textureDimensions(shadowMap).x);
    let slope = 1.0 - abs(dot(oriented, normalize(frame.key.xyz)));
    let position = light_position(world + oriented * (2.0 * frame.shadowCenter.w * texel * (0.3 + 0.7 * slope)));
    if any(abs(position.xy) > vec2(0.998)) || position.z <= 0.0 || position.z >= 1.0 { return 1.0; }
    let uv = position.xy * vec2(0.5, -0.5) + vec2(0.5);
    let depth = position.z - texel * (0.2 + 0.5 * (abs(gradient.x) + abs(gradient.y)));
    if frame.studio.z > 0.0 {
        let searchRadius = min(64.0 * texel, tan(frame.studio.z) * 0.12);
        let size = vec2<i32>(textureDimensions(shadowDepth));
        var separation = 0.0;
        var blockers = 0.0;
        for (var s = 0u; s < 16u; s++) {
            let offset = vogel16[s] * searchRadius;
            let sampleUv = uv + offset;
            if all(sampleUv > vec2(0.0)) && all(sampleUv < vec2(1.0)) {
                let pixel = clamp(vec2<i32>(sampleUv * vec2<f32>(size)), vec2(0), size - vec2(1));
                let packed = textureLoad(shadowDepth, pixel, 0).rgb;
                let stored = dot(packed, vec3(255.0, 65280.0, 16711680.0)) / 16777215.0;
                let tapOffset = (vec2<f32>(pixel) + vec2(0.5)) / vec2<f32>(size) - uv;
                let receiverDepth = depth + dot(gradient, tapOffset);
                if stored < receiverDepth - texel * 0.5 {
                    separation += receiverDepth - stored;
                    blockers += 1.0;
                }
            }
        }
        if blockers == 0.0 { return 1.0; }
        let radius = clamp(tan(frame.studio.z) * separation / blockers, texel * 1.5, texel * 32.0);
        var value = 0.0;
        var weightSum = 0.0;
        for (var s = 0u; s < 16u; s++) {
            let offset = vogel16[s] * radius;
            let w = 1.0 - 0.35 * dot(vogel16[s], vogel16[s]);
            value += w * textureSampleCompareLevel(shadowMap, shadowFiltering, uv + offset, 0, depth + dot(gradient, offset));
            weightSum += w;
        }
        return mix(1.0, value / weightSum, shadowWeight);
    }
    var value = 0.0;
    for (var y = -1; y <= 1; y++) {
        for (var x = -1; x <= 1; x++) {
            let offset = vec2(f32(x), f32(y)) * texel * 1.5;
            let weight = f32((2 - abs(x)) * (2 - abs(y)));
            value += weight * textureSampleCompareLevel(shadowMap, shadowFiltering, uv + offset, 0, depth + dot(gradient, offset));
        }
    }
    return mix(1.0, value / 16.0, shadowWeight);
}

@vertex fn scene_vertex(@location(0) position: vec3<f32>, @location(1) normal: vec3<f32>, @location(2) uv: vec2<f32>) -> Vertex {
    let v = position - frame.focus.xyz;
    let x = frame.camera.x * v.x + frame.camera.y * v.z;
    let z = -frame.camera.y * v.x + frame.camera.x * v.z;
    let y = frame.camera.z * v.y - frame.camera.w * z;
    let depth = frame.camera.w * v.y + frame.camera.z * z + frame.projection.x;
    let far = frame.projection.z;
    let clipZ = far / (far - 0.1) * depth - 0.1 * far / (far - 0.1);
    return Vertex(vec4(x * frame.projection.y, y * 3.14, clipZ, depth), normal, uv, position.y, position);
}

// 4x MSAA Inverted-Hull Geometry Outline pass with position-welded normals and PMX per-vertex EdgeScale.
@vertex fn outline_vertex(
    @location(0) position: vec3<f32>,
    @location(1) normal: vec3<f32>,
    @location(2) uv: vec2<f32>,
    @location(3) outline: vec4<f32>
) -> OutlineVertex {
    let v = position - frame.focus.xyz;
    let x = frame.camera.x * v.x + frame.camera.y * v.z;
    let z = -frame.camera.y * v.x + frame.camera.x * v.z;
    let y = frame.camera.z * v.y - frame.camera.w * z;
    let depth = frame.camera.w * v.y + frame.camera.z * z + frame.projection.x;

    let on = safe_unit(outline.xyz, safe_unit(normal, vec3(0.0, 0.0, -1.0)));
    let nx = frame.camera.x * on.x + frame.camera.y * on.z;
    let nz = -frame.camera.y * on.x + frame.camera.x * on.z;
    let ny = frame.camera.z * on.y - frame.camera.w * nz;

    let role = clamp(u32(material.id.y + 0.5), 0u, 15u);
    let roleScale = select(select(1.0, 0.78, role == 2u), 0.48, role == 1u);
    let rawEdge = material.surface.z * clamp(outline.w, 0.0, 4.0);
    let resScale = clamp(frame.viewport.y / 600.0, 0.65, 2.8);
    let safeDepth = max(depth, 0.1);
    let distScale = clamp(frame.projection.w * 0.76 / max(safeDepth, 0.2), 0.48, 1.28);
    let pxWidth = clamp(rawEdge * 1.32 * distScale * roleScale, 0.0, 2.25) * resScale;

    let n2 = vec2(nx, ny);
    let nLen = length(n2);
    let dir2 = select(vec2(0.0), n2 / max(nLen, 0.35), nLen > 1e-4 && pxWidth > 0.001);
    let pushOffset = select(0.0, max(frame.projection.w, 1.0) * 0.0028, pxWidth > 0.001);
    let pushedDepth = depth + pushOffset;
    let far = frame.projection.z;
    let clipZ = far / (far - 0.1) * pushedDepth - 0.1 * far / (far - 0.1);
    let scaleRatio = select(1.0, pushedDepth / safeDepth, depth > 0.1);
    let baseClip = vec2(x * frame.projection.y, y * 3.14) * scaleRatio;
    let clipOffset = dir2 * pxWidth * vec2(2.0 / max(frame.viewport.x, 1.0), 2.0 / max(frame.viewport.y, 1.0)) * max(pushedDepth, 0.1);
    return OutlineVertex(vec4(baseClip + clipOffset, clipZ, pushedDepth), uv);
}

fn decode_srgb(c: vec3<f32>) -> vec3<f32> {
    return select(c / 12.92, pow((c + vec3(0.055)) / 1.055, vec3(2.4)), c > vec3(0.04045));
}

@fragment fn outline_fragment(v: OutlineVertex) -> @location(0) vec4<f32> {
    let texel = textureSample(albedo, filtering, v.uv);
    let alpha = effective_alpha(texel.a);
    let edgeAlpha = clamp(material.surface.w, 0.0, 1.0);
    if alpha < 0.995 || edgeAlpha <= 0.001 { discard; }

    let unpremul = clamp(texel.rgb / max(texel.a, 0.00001) * material.morphMul.rgb + material.morphAdd.rgb, vec3(0.0), vec3(1.5));
    let surfBase = mix(unpremul, decode_srgb(material.paint.rgb), material.paint.w) * material.diffuse.rgb;
    let luma = dot(surfBase, vec3(0.2126, 0.7152, 0.0722));
    // Rich chroma-boosted anime ink harmonized with underlying surface hue (warm sienna on skin, deep slate-teal on hair).
    let chromaBoost = clamp(mix(vec3(luma), surfBase, 1.65), vec3(0.0), vec3(1.2));
    let autoInk = clamp(chromaBoost * 0.16 + vec3(0.012, 0.009, 0.014), vec3(0.006), vec3(0.32));
    let authoredLinear = decode_srgb(clamp(material.edge.yzw, vec3(0.0), vec3(1.0)));
    let tintWeight = select(0.62, clamp(material.surface.y, 0.0, 1.0), material.finish.z != 0.0);
    let exposureComp = 1.0 / max(frame.environment.w, 0.35);
    let ink = mix(authoredLinear, autoInk, tintWeight) * exposureComp;
    return vec4(ink * edgeAlpha, edgeAlpha);
}

fn diffuse_color(base: vec3<f32>, vh: f32) -> vec3<f32> {
    let f0 = mix(vec3(material.pbr.z), base, material.pbr.y);
    let fresnel = f0 + (vec3(1.0) - f0) * pow(1.0 - vh, 5.0);
    return base * (1.0 - material.pbr.y) * (vec3(1.0) - fresnel);
}

fn diffuse_fill(diffuse: vec3<f32>, normal: vec3<f32>) -> vec3<f32> {
    let hemisphere = mix(vec3(0.70, 0.80, 1.02), vec3(1.02, 0.96, 0.88), normal.y * 0.5 + 0.5);
    return diffuse * hemisphere * frame.environment.x;
}

fn studio_reflection(normal: vec3<f32>, view: vec3<f32>, roughness: f32, f0: vec3<f32>) -> vec3<f32> {
    if frame.studio.y == 0.0 { return vec3(0.0); }
    let axis = normalize(frame.key.xyz);
    let reference = select(vec3(0.0, 1.0, 0.0), vec3(0.0, 0.0, 1.0), abs(axis.y) > 0.95);
    let right = normalize(cross(reference, axis));
    let up = cross(axis, right);
    let reflected = reflect(-view, normal);
    let direction = vec3(dot(reflected, right), dot(reflected, up), dot(reflected, axis));
    let uv = vec2(atan2(direction.x, direction.z) / 6.2831853 + 0.5, acos(clamp(direction.y, -1.0, 1.0)) / 3.14159265);
    let level = roughness * f32(textureNumLevels(studioEnvironment) - 1u);
    let radiance = textureSampleLevel(studioEnvironment, environmentFiltering, uv, level).rgb;
    let nv = clamp(dot(normal, view), 0.00390625, 0.99609375);
    let brdf = textureSampleLevel(studioBrdf, filtering, vec2(nv, clamp(roughness, 0.00390625, 0.99609375)), 0.0).rg;
    return radiance * (f0 * brdf.x + vec3(brdf.y)) * frame.studio.y;
}

fn cotangent_frame(n: vec3<f32>, d: Derivatives) -> mat3x3<f32> {
    let determinant = d.uvDx.x * d.uvDy.y - d.uvDx.y * d.uvDy.x;
    let candidate = (d.worldDx * d.uvDy.y - d.worldDy * d.uvDx.y) * select(-1.0, 1.0, determinant >= 0.0);
    let projected = candidate - n * dot(n, candidate);
    let valid = abs(determinant) > max(1e-20, 1e-4 * length(d.uvDx) * length(d.uvDy)) && dot(projected, projected) > 1e-20;
    let fallbackAxis = select(vec3(1.0, 0.0, 0.0), vec3(0.0, 0.0, 1.0), abs(n.x) > 0.9);
    let fallbackT = normalize(cross(fallbackAxis, n));
    let t = select(fallbackT, projected * inverseSqrt(max(dot(projected, projected), 1e-20)), valid);
    let b = cross(n, t);
    return mat3x3(t, b, n);
}

// Kajiya-Kay dual-lobe shifted hair highlight ("angel halo") with sawtooth strand-lock teeth and crown-to-tip depth.
fn kajiya_hair_specular(bitangent: vec3<f32>, normal: vec3<f32>, view: vec3<f32>, light: vec3<f32>, base: vec3<f32>, uv: vec2<f32>) -> vec3<f32> {
    let strength = material.sheenTint.w;
    if strength <= 0.0 { return vec3(0.0); }
    let sum = view + light;
    let h = sum * inverseSqrt(max(dot(sum, sum), 0.000001));
    let verticalProj = vec3(0.0, -1.0, 0.0) - normal * (-normal.y);
    let verticalLen2 = dot(verticalProj, verticalProj);
    let coherentTangent = select(bitangent, verticalProj * inverseSqrt(max(verticalLen2, 1e-8)), verticalLen2 > 0.02);
    let alignedUv = bitangent * select(-1.0, 1.0, dot(bitangent, coherentTangent) >= 0.0);
    let strandDir = normalize(mix(coherentTangent, alignedUv, 0.22));
    // Crisp anime sawtooth + multi-harmonic strand-lock modulation breaks uniform plastic bands into individual locks.
    let saw = fract(uv.x * 29.0) * 2.0 - 1.0;
    let fineTooth = 0.042 * (saw * (1.0 - 0.35 * abs(saw))) + 0.024 * sin(uv.x * 137.0) + 0.015 * sin(uv.x * 389.0 + 1.1);
    let strandMask = 0.72 + 0.28 * sin(uv.x * 193.0 + 0.6);
    let shift1 = material.band.w + fineTooth;
    let shift2 = material.band.w * 0.32 - 0.15 + fineTooth * 1.4;
    let t1 = normalize(strandDir + normal * shift1);
    let t2 = normalize(strandDir + normal * shift2);
    let th1 = dot(t1, h);
    let th2 = dot(t2, h);
    let sin1 = sqrt(max(0.0, 1.0 - th1 * th1));
    let sin2 = sqrt(max(0.0, 1.0 - th2 * th2));
    let atten1 = smoothstep(-1.0, 0.0, th1);
    let atten2 = smoothstep(-1.0, 0.0, th2);
    let facing = smoothstep(-0.15, 0.35, dot(normal, light));
    let primary = atten1 * pow(sin1, 160.0) * vec3(0.96, 0.99, 1.02) * 0.32 * strandMask;
    let secondaryTint = mix(base * 1.45 + vec3(0.06), vec3(1.0), 0.24);
    let secondary = atten2 * pow(sin2, 36.0) * secondaryTint * 0.28;
    return (primary + secondary) * facing * strength;
}

// Charlie microfiber sheen BRDF for cloth, velvet, and hosiery grazing highlights.
fn charlie_sheen(nh: f32, nv: f32, nl: f32, roughness: f32) -> f32 {
    let r = clamp(roughness, 0.12, 1.0);
    let invR = 1.0 / r;
    let sin2 = max(1.0 - nh * nh, 0.0001);
    let d = (2.0 + invR) * pow(sin2, invR * 0.5) / 6.2831853;
    let v = 1.0 / max(4.0 * (nl + nv - nl * nv), 0.1);
    return d * v;
}

// Real-time 3D analytic anime facial SDF evaluated in eye-centered head coordinates when no external sdfMap is bound.
fn analytic_face_sdf(world: vec3<f32>, light: vec3<f32>) -> f32 {
    let fwd = normalize(frame.headForward.xyz);
    let upRef = select(vec3(0.0, 1.0, 0.0), vec3(0.0, 0.0, 1.0), abs(fwd.y) > 0.95);
    let right = normalize(cross(fwd, upRef));
    let up = cross(right, fwd);
    let rel = (world - frame.head.xyz) / max(frame.head.w, 0.01);

    let lHoriz = normalize(vec3(light.x, light.y * 0.30, light.z) + vec3(0.0, 0.0, 1e-5));
    let cosFront = dot(fwd, lHoriz);
    let sideDot = dot(right, lHoriz);
    let sideSign = select(-1.0, 1.0, sideDot >= 0.0);

    let mx = dot(right, rel) * sideSign;
    let hy = dot(up, rel);
    let hz = dot(fwd, rel);

    // Smooth yaw-adaptive cheek terminator + Rembrandt under-eye lit cheek triangle on shadow side.
    var field = 0.56 + 0.40 * mx + 0.16 * hz + 0.06 * hy;
    let cheekTriangle = 0.22 * exp(-pow((mx + 0.34) / 0.19, 2.0) - pow((hy + 0.18) / 0.15, 2.0));
    field += cheekTriangle * smoothstep(0.85, 0.20, cosFront);

    // Crisp miniature anime nose-wing shadow line only under strong side-lighting (prevents frontal nose smudges).
    let sideStrength = smoothstep(0.42, 0.78, abs(sideDot));
    let noseT = clamp((hy + 0.28) / 0.20, 0.0, 1.0);
    let noseWidth = 0.030 * (1.0 - 0.72 * noseT);
    let inNose = smoothstep(-noseWidth - 0.008, -noseWidth + 0.006, mx)
               * smoothstep(-0.003, -0.012, mx)
               * smoothstep(0.0, 0.15, noseT) * smoothstep(1.0, 0.85, noseT);
    field -= 0.20 * inNose * sideStrength;

    // Delicate lower-lip / chin-underside blush shadow.
    let chinShadow = smoothstep(-0.56, -0.78, hy) * 0.14;
    field -= chinShadow;

    let threshold = clamp(0.50 - 0.46 * cosFront - material.band.x * 0.35, 0.03, 0.96);
    let soft = clamp(material.band.y * 0.45, 0.025, 0.09);
    return smoothstep(-soft, soft, field - threshold);
}

fn studio_surface(
    rawNormal: vec3<f32>,
    shadingNormal: vec3<f32>,
    tbn: mat3x3<f32>,
    tbnValid: bool,
    view: vec3<f32>,
    light: vec3<f32>,
    base: vec3<f32>,
    authored: vec3<f32>,
    sphereAdd: vec3<f32>,
    visible: f32,
    world: vec3<f32>,
    uv: vec2<f32>,
    roughSample: f32,
    sdfSample: f32,
    coordGrad: f32,
    variance: f32
) -> vec3<f32> {
    let roleCode = clamp(u32(material.id.y + 0.5), 0u, 15u);
    let n = shadingNormal;
    let headDist = length(world - frame.head.xyz) / max(frame.head.w, 0.01);
    let headRelY = (world.y - frame.head.y) / max(frame.head.w, 0.01);
    let skinHeadMask = select(
        0.0,
        smoothstep(1.42, 1.02, headDist) * smoothstep(-0.92, -0.58, headRelY),
        roleCode == 2u && frame.head.w > 0.0
    );
    let faceWeight = select(skinHeadMask, 1.0, roleCode == 1u && frame.head.w > 0.0);
    let smoothStrength = max(material.id.z, 0.90 * skinHeadMask);
    var shapeNormal = n;
    if smoothStrength > 0.0 && frame.head.w > 0.0 {
        let proxy = normalize((world - frame.head.xyz) * vec3(1.0, 0.78, 1.12) - frame.headForward.xyz * (frame.head.w * 0.25));
        shapeNormal = normalize(mix(n, proxy, smoothStrength));
    }

    // Suppress blocky orthographic shadow-map self-acne on Face, Eye, and head-region Skin; hair_drop_shadow + analytic SDF sculpt them cleanly.
    let rawVis = select(visible, mix(visible, mix(1.0, visible, 0.18), faceWeight), faceWeight > 0.0);
    let effectiveVis = select(rawVis, mix(1.0, visible, 0.18), roleCode == 3u && frame.head.w > 0.0);

    let sum = view + light;
    let halfVector = sum * inverseSqrt(max(dot(sum, sum), 0.000001));
    let nv = max(dot(n, view), 0.0001);
    let nl = max(dot(n, light), 0.0);
    let nh = max(dot(n, halfVector), 0.0);
    let vh = max(dot(view, halfVector), 0.0);

    var surfaceRoughness = material.pbr.x;
    if material.maps.w > 0.0 { surfaceRoughness = clamp(roughSample, 0.08, 1.0); }
    let roughness = clamp(sqrt(surfaceRoughness * surfaceRoughness + variance), 0.08, 1.0);
    let alpha = roughness * roughness;
    let a2 = alpha * alpha;
    let denominator = nh * nh * (a2 - 1.0) + 1.0;
    var distribution = a2 / (3.14159265 * denominator * denominator);
    var smith = 0.5 / max(nl * sqrt(nv * nv * (1.0 - a2) + a2) + nv * sqrt(nl * nl * (1.0 - a2) + a2), 0.00001);

    let t = tbn[0] * cos(material.layers.y) + tbn[1] * sin(material.layers.y);
    let b = cross(n, t);
    let anisotropy = select(0.0, material.layers.x, tbnValid);
    if anisotropy > 0.0 {
        let aspect = sqrt(1.0 - 0.9 * anisotropy);
        let at = alpha / aspect;
        let ab = alpha * aspect;
        let h = vec3(dot(t, halfVector) / at, dot(b, halfVector) / ab, nh);
        distribution = 1.0 / (3.14159265 * at * ab * max(pow(dot(h, h), 2.0), 1e-12));
        let lambdaV = length(vec3(at * dot(t, view), ab * dot(b, view), nv));
        let lambdaL = length(vec3(at * dot(t, light), ab * dot(b, light), nl));
        smith = 0.5 / max(nl * lambdaV + nv * lambdaL, 0.00001);
    }

    let f0 = mix(vec3(material.pbr.z), base, material.pbr.y);
    let fresnel = f0 + (vec3(1.0) - f0) * pow(1.0 - vh, 5.0);
    var diffuse = diffuse_color(base, vh);

    // Subtle crown-to-tip ombré luminosity gradient on Hair adds volumetric depth across long twin-tails and bangs.
    if roleCode == 4u && frame.head.w > 0.0 {
        let hairRelY = clamp((world.y - frame.head.y) / (frame.head.w * 2.4), -1.2, 0.8);
        let hairDepthTint = mix(vec3(0.88, 0.91, 0.97), vec3(1.05, 1.03, 1.00), clamp(hairRelY * 0.5 + 0.65, 0.0, 1.0));
        diffuse *= hairDepthTint;
    }

    let wrap = material.pbr.w;
    let shapeNdl = dot(shapeNormal, light);
    let diffuseCosine = max(0.0, (shapeNdl + wrap) / (1.0 + wrap));
    var diffuseResponse = vec3(diffuseCosine);
    var terminatorLit = diffuseCosine;

    let hasSdf = (u32(material.ambient.w) & 2u) != 0u;
    if hasSdf {
        let fwd = normalize(vec3(frame.headForward.x, 0.0, frame.headForward.z) + vec3(0.0, 0.0, 1e-5));
        let lHoriz = normalize(vec3(light.x, 0.0, light.z) + vec3(0.0, 0.0, 1e-5));
        let cosFront = dot(fwd, lHoriz);
        let threshold = 1.0 - (cosFront * 0.5 + 0.5);
        let coord = sdfSample - threshold + material.band.x;
        let soft = max(material.band.y * 0.25, 0.02);
        let sdfLit = smoothstep(-soft, soft, coord);
        let shadeTint = select(vec3(0.86, 0.68, 0.70), material.shade.rgb, material.shade.w > 0.0);
        diffuseResponse = mix(shadeTint, vec3(1.0), sdfLit);
        terminatorLit = sdfLit;
    } else if faceWeight > 0.0 && frame.head.w > 0.0 {
        let sdfLit = analytic_face_sdf(world, light);
        let shadeTint = select(vec3(0.88, 0.71, 0.73), material.shade.rgb, material.shade.w > 0.0);
        let weight = select(0.92, material.shade.w, material.shade.w > 0.0);
        let faceResp = mix(vec3(diffuseCosine), mix(shadeTint, vec3(1.0), sdfLit), weight);
        var bodyResp = vec3(diffuseCosine);
        var bodyTerm = diffuseCosine;
        if material.shade.w > 0.0 {
            let coordinate = shapeNdl + material.band.x;
            let width = max(material.band.y, max(0.5 * coordGrad, 0.0001));
            bodyTerm = smoothstep(-width, width, coordinate);
            bodyResp = mix(bodyResp, mix(material.shade.rgb, vec3(1.0), bodyTerm), material.shade.w);
        }
        diffuseResponse = mix(bodyResp, faceResp, faceWeight);
        terminatorLit = mix(bodyTerm, sdfLit, faceWeight);
    } else if material.shade.w > 0.0 {
        let coordinate = shapeNdl + material.band.x;
        let width = max(material.band.y, max(0.5 * coordGrad, 0.0001));
        let lit = smoothstep(-width, width, coordinate);
        let toonResponse = mix(material.shade.rgb, vec3(1.0), lit);
        diffuseResponse = mix(diffuseResponse, toonResponse, material.shade.w);
        terminatorLit = lit;
    }

    // Jewel-like Anime Eye Optics: upper-eyelid cool-indigo cast shadow, clean sclera, lower-iris caustic & dual cornea catchlights.
    var eyeBonus = vec3(0.0);
    if roleCode == 3u {
        let basePeak = max(base.r, max(base.g, base.b));
        let baseMin = min(base.r, min(base.g, base.b));
        let baseSat = (basePeak - baseMin) / max(basePeak, 0.001);
        let isSclera = basePeak > 0.60 && baseSat < 0.14;

        var eyeV = 0.5;
        if frame.head.w > 0.0 {
            let fwd = normalize(frame.headForward.xyz);
            let upRef = select(vec3(0.0, 1.0, 0.0), vec3(0.0, 0.0, 1.0), abs(fwd.y) > 0.95);
            let right = normalize(cross(fwd, upRef));
            let up = cross(right, fwd);
            let hy = dot(up, (world - frame.head.xyz) / frame.head.w);
            eyeV = clamp((hy + 0.16) / 0.32, 0.0, 1.0);
        }
        let upperLid = smoothstep(0.54, 0.94, eyeV);
        let lidTint = mix(vec3(1.0), vec3(0.55, 0.58, 0.76), upperLid * 0.68);
        if isSclera {
            diffuseResponse = mix(vec3(0.88, 0.87, 0.94), vec3(1.0), 0.72 + 0.28 * diffuseCosine) * lidTint;
        } else {
            diffuseResponse = mix(diffuseResponse, vec3(0.92), 0.48) * lidTint;
            let baseLuma = dot(base, vec3(0.2126, 0.7152, 0.0722));
            let headroom = clamp(1.0 - baseLuma * 0.95, 0.06, 1.0);
            let lowerJewel = pow(1.0 - eyeV, 2.2) * (1.0 - upperLid);
            let irisBoost = max(material.finish.w, 0.20);
            let causticDir = max(0.0, dot(normalize(vec3(-light.x, -light.y * 1.25, light.z)), rawNormal));
            eyeBonus += base * (lowerJewel * 0.42 + pow(causticDir, 2.8) * irisBoost * 1.4) * headroom * frame.key.w;
            // Crisp dual cornea catchlights anchored to upper-left & secondary lower-right optical axes.
            let catchDir1 = normalize(view + normalize(light + vec3(-0.22, 0.32, -0.45)));
            let catchDir2 = normalize(view + normalize(light + vec3(0.26, -0.18, -0.50)));
            let glint1 = smoothstep(0.9966, 0.9990, dot(rawNormal, catchDir1)) * 0.82;
            let glint2 = smoothstep(0.9982, 0.9994, dot(rawNormal, catchDir2)) * 0.38;
            eyeBonus += vec3(1.0, 0.99, 1.02) * (glint1 + glint2) * headroom * frame.key.w;
        }
    } else if material.finish.w > 0.0 {
        let caustic = max(0.0, dot(normalize(vec3(-light.x, -light.y * 1.25, light.z)), rawNormal));
        eyeBonus += base * pow(caustic, 3.0) * material.finish.w * 2.2 * frame.key.w;
    }

    // Subsurface scattering terminator warm band + thin-feature backlight transmission.
    let sssAmount = material.band.z;
    var subsurfaceGlow = vec3(0.0);
    if sssAmount > 0.0 {
        let bandArc = 4.0 * terminatorLit * (1.0 - terminatorLit);
        let curv = clamp(sqrt(variance) * 3.5 + 0.35, 0.25, 1.2);
        let backLight = pow(clamp(dot(view, -light), 0.0, 1.0), 3.0) * pow(1.0 - nv, 2.0) * 0.35;
        subsurfaceGlow = diffuse * material.sss.rgb * (bandArc * curv * 0.48 + backLight) * sssAmount * frame.key.w;
    }

    let directDiffuse = diffuse * diffuseResponse * frame.key.w * effectiveVis + subsurfaceGlow * mix(0.35, 1.0, effectiveVis) + eyeBonus;
    let hairHalo = kajiya_hair_specular(b, n, view, light, base, uv) * frame.key.w * effectiveVis;

    var sheenTerm = vec3(0.0);
    if material.sss.w > 0.0 {
        sheenTerm = material.sheenTint.rgb * charlie_sheen(nh, nv, max(nl, 0.001), roughness) * nl * material.sss.w * frame.key.w * effectiveVis;
    }

    let specScale = select(mix(1.0, 0.35, faceWeight), 0.08, roleCode == 3u);
    let reflScale = select(1.0, 0.10, roleCode == 3u);
    let direct = directDiffuse + (distribution * smith * fresnel * nl * 3.14159265 * specScale) * frame.key.w * effectiveVis + hairHalo + sheenTerm;
    let fill = diffuse_fill(diffuse, shapeNormal);
    let rim = base * (1.0 - material.pbr.y) * pow(1.0 - clamp(nv, 0.0, 1.0), 4.6)
            * smoothstep(-0.2, 0.55, dot(n, -light)) * frame.environment.y * 0.55 * reflScale;
    let reflected = studio_reflection(n, view, roughness, f0) * reflScale;
    var physical = direct + fill + rim + reflected;

    if material.layers.z > 0.0 {
        let coatScale = select(1.0, 0.18, roleCode == 3u);
        let coatRoughness = clamp(sqrt(material.layers.w * material.layers.w + variance), 0.08, 1.0);
        let coatA = pow(coatRoughness, 4.0);
        let coatD = coatA / (3.14159265 * pow(nh * nh * (coatA - 1.0) + 1.0, 2.0));
        let coatV = 0.5 / max(nl * sqrt(nv * nv * (1.0 - coatA) + coatA) + nv * sqrt(nl * nl * (1.0 - coatA) + coatA), 0.00001);
        let coatF = material.layers.z * coatScale * (0.04 + 0.96 * pow(1.0 - vh, 5.0));
        let coatViewF = material.layers.z * coatScale * (0.04 + 0.96 * pow(1.0 - clamp(nv, 0.0, 1.0), 5.0));
        let coatLight = coatD * coatV * coatF * nl * 3.14159265 * frame.key.w * effectiveVis;
        let coatReflection = studio_reflection(n, view, coatRoughness, vec3(0.04)) * material.layers.z * coatScale;
        physical = direct * (1.0 - coatF) + (fill + rim + reflected) * (1.0 - coatViewF) + vec3(coatLight) + coatReflection;
    }
    physical += sphereAdd * mix(0.38, 0.92, effectiveVis) * clamp(frame.key.w, 0.45, 1.45);
    return mix(physical, authored, material.finish.y);
}

struct SampledInputs {
    geomNormal: vec3<f32>,
    normal: vec3<f32>,
    view: vec3<f32>,
    light: vec3<f32>,
    d: Derivatives,
    tbn: mat3x3<f32>,
    tbnValid: bool,
    sampleUv: vec2<f32>,
    texel: vec4<f32>,
    sphereSample: vec3<f32>,
    toonSample: vec3<f32>,
    roughSample: f32,
    sdfSample: f32,
    coordGrad: f32,
    ndl: f32,
    evalRole: u32,
    alpha: f32,
}

struct ShadeOutput {
    rgb: vec3<f32>,
    albedoRgb: vec3<f32>,
    alpha: f32,
}

// Uniform-flow derivative and implicit-LOD texture fetch stage; contains no discard so scene_opaque preserves Hardware Early-Z.
fn sample_fragment_inputs(v: Vertex, front: bool) -> SampledInputs {
    let geomNormal = safe_unit(v.normal, vec3(0.0, 0.0, -1.0)) * select(-1.0, 1.0, front);
    let light = normalize(frame.key.xyz);
    let forward = vec3(-frame.camera.y * frame.camera.z, frame.camera.w, frame.camera.x * frame.camera.z);
    let eye = frame.focus.xyz - forward * frame.projection.x;
    let view = safe_unit(eye - v.world, -forward);

    let projected = light_position(v.world);
    let receiver = vec3(projected.xy * vec2(0.5, -0.5) + vec2(0.5), projected.z);
    let d = Derivatives(
        dpdx(v.world), dpdy(v.world),
        dpdx(v.uv), dpdy(v.uv),
        dpdx(geomNormal), dpdy(geomNormal),
        dpdx(receiver), dpdy(receiver)
    );
    let coordGrad = fwidth(dot(geomNormal, light));
    let tbn = cotangent_frame(geomNormal, d);
    let detUv = d.uvDx.x * d.uvDy.y - d.uvDx.y * d.uvDy.x;
    let tbnValid = abs(detUv) > max(1e-20, 1e-4 * length(d.uvDx) * length(d.uvDy));

    var sampleUv = v.uv;
    if material.finish.w > 0.0 && tbnValid {
        let viewTS = vec3(dot(view, tbn[0]), dot(view, tbn[1]), max(dot(view, geomNormal), 0.25));
        sampleUv -= viewTS.xy / viewTS.z * (material.finish.w * 0.035);
    }

    let texel = textureSample(albedo, filtering, sampleUv);
    var sphereSample = vec3(0.0);
    if material.maps.y != 0.0 {
        sphereSample = textureSample(sphereMap, filtering, vec2(
            (frame.camera.x * geomNormal.x + frame.camera.y * geomNormal.z) * 0.5 + 0.5,
            0.5 - (frame.camera.z * geomNormal.y - frame.camera.w * (-frame.camera.y * geomNormal.x + frame.camera.x * geomNormal.z)) * 0.5
        )).rgb;
    }
    var roughSample = 1.0;
    if material.maps.w != 0.0 {
        roughSample = textureSample(roughnessMap, filtering, sampleUv).r;
    }
    let mapMask = u32(material.ambient.w);
    var normal = geomNormal;
    if (mapMask & 1u) != 0u && material.finish.x > 0.0 {
        let normalSample = textureSample(normalMap, filtering, sampleUv).xyz * 2.0 - vec3(1.0);
        if tbnValid {
            let perturbed = vec3(normalSample.xy * material.finish.x, max(normalSample.z, 0.05));
            normal = safe_unit(tbn * perturbed, geomNormal);
        }
    }
    var sdfSample = 0.5;
    if (mapMask & 2u) != 0u {
        let fwdH = normalize(vec3(frame.headForward.x, 0.0, frame.headForward.z) + vec3(0.0, 0.0, 1e-5));
        let rightH = vec3(-fwdH.z, 0.0, fwdH.x);
        let lightSide = dot(rightH, light);
        let sdfUv = vec2(select(sampleUv.x, 1.0 - sampleUv.x, lightSide < 0.0), sampleUv.y);
        sdfSample = textureSample(sdfMap, filtering, sdfUv).r;
    }

    let evalRole = clamp(u32(material.id.y + 0.5), 0u, 15u);
    let headDist = length(v.world - frame.head.xyz) / max(frame.head.w, 0.01);
    let headRelY = (v.world.y - frame.head.y) / max(frame.head.w, 0.01);
    let skinHeadMask = select(
        0.0,
        smoothstep(1.42, 1.02, headDist) * smoothstep(-0.92, -0.58, headRelY),
        evalRole == 2u && frame.head.w > 0.0
    );
    let evalSmooth = max(material.id.z, 0.90 * skinHeadMask);
    var evalShapeNormal = normal;
    if frame.studio.x != 0.0 && evalSmooth > 0.0 && frame.head.w > 0.0 {
        let proxy = safe_unit((v.world - frame.head.xyz) * vec3(1.0, 0.78, 1.12) - frame.headForward.xyz * (frame.head.w * 0.25), normal);
        evalShapeNormal = safe_unit(mix(normal, proxy, evalSmooth), normal);
    }

    let ndl = dot(evalShapeNormal, light);
    var toonSample = vec3(1.0);
    if material.maps.z != 0.0 {
        toonSample = textureSample(toonMap, filtering, vec2(0.5, 1.0 - clamp(ndl + 0.5, 0.0, 1.0))).rgb;
    }
    let alpha = effective_alpha(texel.a);
    return SampledInputs(
        geomNormal, normal, view, light, d, tbn, tbnValid, sampleUv,
        texel, sphereSample, toonSample, roughSample, sdfSample, coordGrad, ndl, evalRole, alpha
    );
}

// Heavy PCSS shadow visibility and anime/PBR shading stage: runs ONLY for surviving non-discarded fragments.
fn shade_fragment_inputs(v: Vertex, s: SampledInputs) -> ShadeOutput {
    let morphedRgb = clamp(s.texel.rgb / max(s.texel.a, 0.00001) * material.morphMul.rgb + material.morphAdd.rgb, vec3(0.0), vec3(2.0));
    let base = mix(morphedRgb, decode_srgb(material.paint.rgb), material.paint.w);

    let halfSum = s.light + s.view;
    let halfDirection = halfSum * inverseSqrt(max(dot(halfSum, halfSum), 0.000001));
    let diffuseTint = clamp(material.diffuse.rgb + material.ambient.rgb, vec3(0.0), vec3(1.0));
    var rgb = base * diffuseTint;
    var studioBase = base * material.diffuse.rgb;
    var sphereAdd = vec3(0.0);

    if material.maps.y != 0.0 {
        if material.maps.y == 1.0 {
            rgb *= s.sphereSample;
            let sphStrength = select(0.72, 0.18, s.evalRole == 1u || s.evalRole == 2u);
            studioBase *= mix(vec3(1.0), s.sphereSample, sphStrength);
        } else {
            rgb += s.sphereSample;
            let spaScale = select(1.0, 0.22, s.evalRole == 1u || s.evalRole == 2u);
            sphereAdd = s.sphereSample * spaScale;
        }
    }
    if material.maps.z != 0.0 {
        rgb *= s.toonSample;
    }

    let variance = min(0.25, 0.5 * (dot(s.d.normalDx, s.d.normalDx) + dot(s.d.normalDy, s.d.normalDy)));
    if material.specular.w > 0.0 && any(material.specular.rgb > vec3(0.0)) {
        let power = material.specular.w;
        let filteredPower = 1.0 / (1.0 / power + variance);
        let energy = (filteredPower + 2.0) / (power + 2.0);
        rgb += material.specular.rgb * energy * pow(max(dot(s.normal, halfDirection), 0.0), filteredPower);
    }

    if frame.studio.x != 0.0 {
        let visible = visibility(v.world, s.geomNormal, s.d);
        if material.finish.z != 0.0 {
            rgb = studio_surface(
                s.geomNormal, s.normal, s.tbn, s.tbnValid, s.view, s.light,
                studioBase, rgb, sphereAdd, visible, v.world, s.sampleUv,
                s.roughSample, s.sdfSample, s.coordGrad, variance
            );
        } else {
            let litFactor = smoothstep(-0.12, 0.38, s.ndl) * visible;
            let warmTerminator = vec3(1.0, 0.78, 0.76) * (4.0 * litFactor * (1.0 - litFactor)) * 0.065;
            let celShade = mix(vec3(0.72, 0.68, 0.78), vec3(1.01, 0.99, 0.98), litFactor);
            let lightScale = clamp(0.64 + 0.33 * frame.key.w, 0.0, 2.5);
            let rim = pow(1.0 - clamp(dot(s.normal, s.view), 0.0, 1.0), 4.4)
                    * smoothstep(-0.2, 0.5, dot(s.normal, -s.light)) * frame.environment.y * 0.45;
            let softReflect = studio_reflection(s.normal, s.view, 0.48, vec3(0.03)) * 0.12;
            rgb = rgb * (celShade * lightScale + warmTerminator) + base * rim + softReflect;
        }
    }
    if frame.floorLight.z != 0.0 { rgb *= vec3(1.12, 0.84, 0.89); }
    return ShadeOutput(rgb, base * material.diffuse.rgb, s.alpha);
}

fn pick_value(v: Vertex) -> vec4<u32> {
    let edge = vec4<u32>(clamp(material.edge, vec4(0.0), vec4(1.0)) * 15.0 + vec4(0.5));
    let packedEdge = (edge.x << 12u) | (edge.y << 8u) | (edge.z << 4u) | edge.w;
    let role = clamp(u32(material.id.y + 0.5), 0u, 15u);
    let tint = u32(clamp(material.surface.y, 0.0, 1.0) * 15.0 + 0.5);
    let matWord = (u32(material.id.x) + 1u) | (role << 8u) | (tint << 12u);
    return vec4(matWord, bitcast<u32>(v.height) & 65535u, bitcast<u32>(v.height) >> 16u, packedEdge);
}

@fragment fn scene_opaque_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb, 1.0);
}

@fragment fn scene_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    if (!front && material.surface.x == 0.0) || s.alpha < 0.995 { discard; }
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb, 1.0);
}

@fragment fn translucent_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    if (!front && material.surface.x == 0.0) || s.alpha <= 0.00392 || s.alpha >= 0.995 { discard; }
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb * out.alpha, out.alpha);
}

@fragment fn brow_bleed_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    let seeThrough = clamp(material.maps.x, 0.0, 1.0);
    if !front || seeThrough <= 0.0 || s.alpha <= 0.05 { discard; }
    var viewGate = 1.0;
    if frame.head.w > 0.0 {
        let viewCos = dot(normalize(frame.headForward.xyz), s.view);
        viewGate = smoothstep(0.42, 0.76, viewCos);
    }
    let normalGate = smoothstep(0.10, 0.42, dot(s.geomNormal, s.view));
    let bleedAlpha = s.alpha * seeThrough * viewGate * normalGate;
    if bleedAlpha <= 0.004 { discard; }
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb * bleedAlpha, bleedAlpha);
}

@fragment fn picking_opaque_fragment(v: Vertex) -> Fragment {
    let texel = textureSample(albedo, filtering, v.uv);
    let unpremul = clamp(texel.rgb / max(texel.a, 0.00001) * material.morphMul.rgb + material.morphAdd.rgb, vec3(0.0), vec3(1.0));
    let base = mix(unpremul, decode_srgb(material.paint.rgb), material.paint.w) * material.diffuse.rgb;
    return Fragment(vec4(v.position.w, base.r, base.g, base.b), pick_value(v));
}

@fragment fn picking_fragment(v: Vertex, @builtin(front_facing) front: bool) -> Fragment {
    let texel = textureSample(albedo, filtering, v.uv);
    let alpha = effective_alpha(texel.a);
    if (!front && material.surface.x == 0.0) || alpha <= 0.15 { discard; }
    let unpremul = clamp(texel.rgb / max(texel.a, 0.00001) * material.morphMul.rgb + material.morphAdd.rgb, vec3(0.0), vec3(1.0));
    let base = mix(unpremul, decode_srgb(material.paint.rgb), material.paint.w) * material.diffuse.rgb;
    return Fragment(vec4(v.position.w, base.r, base.g, base.b), pick_value(v));
}
