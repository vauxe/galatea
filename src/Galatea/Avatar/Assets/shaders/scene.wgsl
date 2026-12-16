struct Frame {
    focus: vec4<f32>, camera: vec4<f32>, projection: vec4<f32>, viewport: vec4<f32>,
    key: vec4<f32>, environment: vec4<f32>, shadowCenter: vec4<f32>, studio: vec4<f32>,
    head: vec4<f32>, headForward: vec4<f32>, head_up: vec4<f32>, post: vec4<f32>,
}
@group(0) @binding(0) var<uniform> frame: Frame;
struct Material {
    diffuse: vec4<f32>, id: vec4<f32>, surface: vec4<f32>, edge: vec4<f32>,
    specular: vec4<f32>, ambient: vec4<f32>, maps: vec4<f32>,
    pbr: vec4<f32>, finish: vec4<f32>, layers: vec4<f32>, paint: vec4<f32>,
    shade: vec4<f32>, band: vec4<f32>, sss: vec4<f32>, sheenTint: vec4<f32>,
    morphMul: vec4<f32>, morphAdd: vec4<f32>,
    policy: vec4<f32>, // alpha policy, cutoff, authored shading, reserved
    mtoon: vec4<f32>,  // shift, toony, outline mode, width
    shadeColor: vec4<f32>, // linear shadow multiplier, outline lighting mix
    matcapColor: vec4<f32>,
    uvTransform: vec4<f32>, // scale.xy, offset.zw
}
@group(1) @binding(0) var albedo: texture_2d<f32>;
@group(1) @binding(1) var filtering: sampler;
@group(1) @binding(2) var<uniform> material: Material;
@group(1) @binding(3) var sphereMap: texture_2d<f32>;
@group(1) @binding(4) var toonMap: texture_2d<f32>;
@group(1) @binding(5) var roughnessMap: texture_2d<f32>;
@group(1) @binding(6) var normalMap: texture_2d<f32>;
@group(1) @binding(7) var sdfMap: texture_2d<f32>;
@group(2) @binding(0) var shadowMap: texture_depth_2d;
@group(2) @binding(1) var shadowFiltering: sampler_comparison;
@group(2) @binding(2) var studioEnvironment: texture_2d<f32>;
@group(2) @binding(3) var environmentFiltering: sampler;
@group(2) @binding(4) var studioBrdf: texture_2d<f32>;
// The shadow pass also packs 24-bit depth into RGBA8 for portable raw blocker reads.
@group(2) @binding(5) var shadowDepth: texture_2d<f32>;

struct Vertex { @builtin(position) position: vec4<f32>, @location(0) normal: vec3<f32>, @location(1) uv: vec2<f32>, @location(2) height: f32, @location(3) world: vec3<f32>, @location(4) edgeScale: f32 }
struct OutlineVertex { @builtin(position) position: vec4<f32>, @location(0) uv: vec2<f32>, @location(1) edge: f32, @location(2) ndl: f32 }
struct Fragment { @location(0) geometry: vec4<u32>, @location(1) picking: vec4<u32> }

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

fn light_position(world: vec3<f32>) -> vec3<f32> {
    let light = normalize(frame.key.xyz);
    let up = select(vec3(0.0, 1.0, 0.0), vec3(0.0, 0.0, 1.0), abs(light.y) > 0.95);
    let right = normalize(cross(up, -light));
    let vertical = cross(-light, right);
    let relative = (world - frame.shadowCenter.xyz) / frame.shadowCenter.w;
    return vec3(dot(relative, right), dot(relative, vertical), 0.5 - 0.5 * dot(relative, light));
}

// Deterministic golden-angle Vogel disk for single-map PCSS blocker search and PCF.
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

fn material_uv(uv: vec2<f32>) -> vec2<f32> {
    return uv * material.uvTransform.xy + material.uvTransform.zw;
}

struct ShadowVertex { @builtin(position) position: vec4<f32>, @location(0) uv: vec2<f32> }
@vertex fn shadow_vertex(@location(0) position: vec3<f32>, @location(1) normal: vec3<f32>, @location(2) uv: vec2<f32>) -> ShadowVertex {
    return ShadowVertex(vec4(light_position(position), 1.0), material_uv(uv));
}

const INFERRED = 0.0;
const OPAQUE = 1.0;
const MASK = 2.0;
const BLEND = 3.0;

fn mtoon_lit(ndl: f32) -> f32 {
    let halfWidth = 1.0 - material.mtoon.y;
    return clamp((ndl + material.mtoon.x + halfWidth) / max(2.0 * halfWidth, 1e-4), 0.0, 1.0);
}

// MToon shares binding 4 with PMX's ramp. Shade maps are uploaded opaque.
fn shade_sample(uv: vec2<f32>) -> vec3<f32> {
    return textureSample(toonMap, filtering, uv).rgb;
}

fn mtoon_color(base: vec3<f32>, shade: vec3<f32>, lit: f32) -> vec3<f32> {
    // The surface and outline both supply white when there is no shade map.
    return mix(shade * material.shadeColor.rgb, base, lit);
}

fn effective_alpha(texAlpha: f32) -> f32 {
    if material.policy.x == OPAQUE { return 1.0; }
    return clamp(texAlpha * material.morphMul.w + material.morphAdd.w, 0.0, 1.0);
}

fn shadow_alpha(v: ShadowVertex, front: bool) {
    let alpha = effective_alpha(textureSample(albedo, filtering, v.uv).a);
    if (!front && material.surface.x == 0.0) || alpha < select(0.5, material.policy.y, material.policy.x == MASK) { discard; }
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

fn visibility(world: vec3<f32>, normal: vec3<f32>, d: Derivatives) -> f32 {
    let shadowWeight = frame.environment.z * material.id.w;
    if shadowWeight == 0.0 { return 1.0; }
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
        value += w * textureSampleCompareLevel(shadowMap, shadowFiltering, uv + offset, depth + dot(gradient, offset));
        weightSum += w;
    }
    return mix(1.0, value / weightSum, shadowWeight);
}

fn camera_rotation(v: vec3<f32>) -> vec3<f32> {
    let x = frame.camera.x * v.x + frame.camera.y * v.z;
    let z = -frame.camera.y * v.x + frame.camera.x * v.z;
    let y = frame.camera.z * v.y - frame.camera.w * z;
    return vec3(x, y, frame.camera.w * v.y + frame.camera.z * z);
}

fn view_position(position: vec3<f32>) -> vec3<f32> {
    return camera_rotation(position - frame.focus.xyz) + vec3(0.0, 0.0, frame.projection.x);
}

fn project(view: vec3<f32>) -> vec4<f32> {
    let far = frame.projection.z;
    let clipZ = far / (far - 0.1) * view.z - 0.1 * far / (far - 0.1);
    return vec4(view.x * frame.projection.y, view.y * frame.studio.w, clipZ, view.z);
}

@vertex fn scene_vertex(@location(0) position: vec3<f32>, @location(1) normal: vec3<f32>, @location(2) uv: vec2<f32>, @location(3) outline: vec4<f32>) -> Vertex {
    return Vertex(project(view_position(position)), normal, material_uv(uv), position.y, position, outline.w);
}

// PMX faces -Z. The CPU orthonormalizes the two animated axes, including head roll.
// A row vector times this basis goes to head space, a column vector goes back to world space.
fn head_axes() -> mat3x3<f32> {
    let forward = frame.headForward.xyz;
    let up = frame.head_up.xyz;
    return mat3x3(cross(forward, up), up, forward);
}

fn fringe_light(localLight: vec3<f32>) -> f32 {
    return smoothstep(0.02, 0.28, localLight.y) * smoothstep(0.04, 0.48, localLight.z);
}

@vertex fn fringe_shadow_vertex(@location(0) position: vec3<f32>, @location(2) uv: vec2<f32>) -> ShadowVertex {
    let axes = head_axes();
    let light = normalize(frame.key.xyz) * axes;
    let weight = fringe_light(light);
    let radius = frame.head.w;
    let local = ((position - frame.head.xyz) * axes) / radius;
    // Approximate forehead curvature. Limit travel at grazing angles and pull back only when
    // strictly ahead of the forehead so nearly-flush bangs never clip behind FaceReceiver depth.
    let gap = clamp(local.z - 0.48 + 0.25 * dot(local.xy, local.xy), 0.035, 0.20);
    let tangent = -light.xy * (gap / max(light.z, 0.25)) + vec2(0.0, -0.028);
    let len = length(tangent);
    let maxShift = 0.12;
    let shift = tangent * (maxShift * (1.0 - exp(-9.0 * len)) / max(len, 1e-5));
    let pullBack = min(max(0.0, local.z - 0.50) * 0.25, 0.035);
    let offset = axes * vec3(shift, -pullBack) * (radius * weight);
    return ShadowVertex(project(view_position(position + offset)), material_uv(uv));
}

@fragment fn fringe_shadow_fragment(v: ShadowVertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    shadow_alpha(v, front);
    if fringe_light(normalize(frame.key.xyz) * head_axes()) <= 0.0 { discard; }
    return vec4(0.0);
}

@fragment fn face_fringe_shadow_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let alpha = effective_alpha(textureSample(albedo, filtering, v.uv).a);
    if (!front && material.surface.x == 0.0) || alpha < 0.995 { discard; }
    let weight = fringe_light(normalize(frame.key.xyz) * head_axes());
    let strength = min(0.72, frame.post.z * frame.environment.z * 1.25) * weight;
    // Dst * premultiplied tint + Dst * (1 - strength) preserves painted highlights and blush.
    return vec4(vec3(0.78, 0.57, 0.67) * strength, strength);
}

// 4x MSAA Inverted-Hull Geometry Outline pass with position-welded normals and PMX per-vertex EdgeScale.
@vertex fn outline_vertex(
    @location(0) position: vec3<f32>,
    @location(1) normal: vec3<f32>,
    @location(2) uv: vec2<f32>,
    @location(3) outline: vec4<f32>
) -> OutlineVertex {
    let view = view_position(position);
    let rawEdge = material.surface.z * clamp(outline.w, 0.0, 4.0);
    if rawEdge == 0.0 || material.mtoon.z == 1.0 { return OutlineVertex(project(view), material_uv(uv), 0.0, 0.0); }

    let on = safe_unit(outline.xyz, safe_unit(normal, vec3(0.0, 0.0, -1.0)));
    if material.mtoon.z >= 2.0 {
        let width = material.mtoon.w * max(outline.w, 0.0);
        let ndl = dot(on, normalize(frame.key.xyz));
        let direction = camera_rotation(on);
        if material.mtoon.z == 2.0 {
            return OutlineVertex(project(view + direction * width), material_uv(uv), width, ndl);
        }
        let clip = project(view);
        let offset = direction.xy / max(length(direction.xy), 1e-4)
            * (2.0 * width * frame.viewport.y * clip.w) / frame.viewport.xy;
        return OutlineVertex(vec4(clip.xy + offset, clip.zw), material_uv(uv), width, ndl);
    }
    let nx = frame.camera.x * on.x + frame.camera.y * on.z;
    let nz = -frame.camera.y * on.x + frame.camera.x * on.z;
    let ny = frame.camera.z * on.y - frame.camera.w * nz;

    let role = clamp(u32(material.id.y + 0.5), 0u, 15u);
    let roleScale = select(select(1.0, 0.78, role == 2u), 0.48, role == 1u);
    let projY = frame.studio.w;
    let safeDepth = max(view.z, 0.1);
    // q is inverse projected model height. Peak around bust framing, taper through full body and distance.
    let q = safeDepth / max(frame.projection.w * projY, 0.01);
    let portrait = mix(0.68, 1.10, smoothstep(0.095, 0.17, q));
    let full = mix(portrait, 0.72, smoothstep(0.17, 0.55, q));
    let distScale = mix(full, 0.40, smoothstep(0.55, 1.25, q));
    let ssScale = frame.viewport.z;
    let resScale = clamp(frame.viewport.y / (600.0 * ssScale), 0.65, 3.0) * ssScale;
    let pxWidth = min(rawEdge * 1.32 * distScale * roleScale, 2.25) * resScale;

    let n2 = vec2(nx, ny);
    let dir2 = n2 / max(length(n2), 0.35);
    // Bias along the view ray to preserve screen position. Keep bangs close and recess facial folds.
    let bias = select(select(0.010, 0.0008, role == 4u), 0.028, role == 1u);
    let pushOffset = bias * min(safeDepth / projY, frame.projection.w * 0.35);
    let pushed = project(vec3(view.xy * (1.0 + pushOffset / safeDepth), view.z + pushOffset));
    let offset = dir2 * pxWidth * (2.0 / frame.viewport.xy) * pushed.w;
    return OutlineVertex(vec4(pushed.xy + offset, pushed.zw), material_uv(uv), rawEdge, 0.0);
}

fn decode_srgb(c: vec3<f32>) -> vec3<f32> {
    return select(c / 12.92, pow((c + vec3(0.055)) / 1.055, vec3(2.4)), c > vec3(0.04045));
}

@fragment fn outline_fragment(v: OutlineVertex) -> @location(0) vec4<f32> {
    let texel = textureSample(albedo, filtering, v.uv);
    let alpha = effective_alpha(texel.a);
    var shade = vec3(1.0);
    if material.policy.z != 0.0 && material.maps.z != 0.0 { shade = shade_sample(v.uv); }
    let edgeAlpha = clamp(material.surface.w, 0.0, 1.0);
    if v.edge <= 0.0 || edgeAlpha <= 0.001 { discard; }
    if material.policy.x >= BLEND {
        if alpha <= 0.00392 { discard; }
    } else if alpha < material.policy.y { discard; }

    let unpremul = clamp(texel.rgb / max(texel.a, 0.00001) * material.morphMul.rgb + material.morphAdd.rgb, vec3(0.0), vec3(1.5));
    let surfBase = mix(unpremul, decode_srgb(material.paint.rgb), material.paint.w) * material.diffuse.rgb;
    if material.mtoon.z >= 2.0 {
        let mixed = mtoon_color(surfBase, shade, mtoon_lit(v.ndl)) * frame.key.w + surfBase * frame.environment.x;
        let ink = material.edge.yzw * mix(vec3(1.0), mixed, material.shadeColor.w);
        let opacity = edgeAlpha * select(1.0, alpha, material.policy.x >= BLEND);
        return vec4(ink * opacity, opacity);
    }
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
fn kajiya_hair_specular(bitangent: vec3<f32>, normal: vec3<f32>, view: vec3<f32>, light: vec3<f32>, base: vec3<f32>, uv: vec2<f32>, du: f32) -> vec3<f32> {
    let strength = material.sheenTint.w;
    if strength <= 0.0 { return vec3(0.0); }
    let sum = view + light;
    let h = sum * inverseSqrt(max(dot(sum, sum), 0.000001));
    let verticalProj = vec3(0.0, -1.0, 0.0) - normal * (-normal.y);
    let verticalLen2 = dot(verticalProj, verticalProj);
    let coherentTangent = select(bitangent, verticalProj * inverseSqrt(max(verticalLen2, 1e-8)), verticalLen2 > 0.02);
    let alignedUv = bitangent * select(-1.0, 1.0, dot(bitangent, coherentTangent) >= 0.0);
    let strandDir = normalize(mix(coherentTangent, alignedUv, 0.22));
    // Fade unresolved harmonics at their Nyquist limits and smooth the sawtooth wrap within one pixel.
    let saw = fract(uv.x * 29.0) * 2.0 - 1.0;
    let wrapFade = smoothstep(0.0, max(du * 29.0, 1e-5), 1.0 - abs(saw));
    let lockFade = 1.0 - smoothstep(0.15, 0.5, du * 31.0);
    let fineFade = 1.0 - smoothstep(0.15, 0.5, du * 62.0);
    let fineTooth = lockFade * (0.042 * saw * (1.0 - 0.35 * abs(saw)) * wrapFade + 0.024 * sin(uv.x * 137.0))
                  + fineFade * 0.015 * sin(uv.x * 389.0 + 1.1);
    let strandMask = 0.72 + lockFade * 0.28 * sin(uv.x * 193.0 + 0.6);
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
    let axes = head_axes();
    let rel = ((world - frame.head.xyz) * axes) / max(frame.head.w, 0.01);
    let lHoriz = normalize((light * axes) * vec3(1.0, 0.30, 1.0));
    let cosFront = lHoriz.z;
    let sideDot = lHoriz.x;
    let sideSign = select(-1.0, 1.0, sideDot >= 0.0);

    let mx = rel.x * sideSign;
    let hy = rel.y;
    let hz = rel.z;

    // Smooth yaw-adaptive cheek terminator + Rembrandt under-eye lit cheek triangle on shadow side.
    var field = 0.56 + 0.40 * mx + 0.16 * hz + 0.06 * hy;
    let cheek = vec2((mx + 0.34) / 0.19, (hy + 0.18) / 0.15);
    let cheekTriangle = 0.22 * exp(-dot(cheek, cheek));
    field += cheekTriangle * (1.0 - smoothstep(0.20, 0.85, cosFront));

    // Crisp miniature anime nose-wing shadow line only under strong side-lighting (prevents frontal nose smudges).
    let sideStrength = smoothstep(0.42, 0.78, abs(sideDot));
    let noseT = clamp((hy + 0.28) / 0.20, 0.0, 1.0);
    let noseWidth = 0.030 * (1.0 - 0.72 * noseT);
    let inNose = smoothstep(-noseWidth - 0.008, -noseWidth + 0.006, mx)
               * (1.0 - smoothstep(-0.012, -0.003, mx))
               * smoothstep(0.0, 0.15, noseT) * (1.0 - smoothstep(0.85, 1.0, noseT));
    field -= 0.20 * inNose * sideStrength;

    // Delicate lower-lip / chin-underside blush shadow.
    let chinShadow = (1.0 - smoothstep(-0.78, -0.56, hy)) * 0.14;
    field -= chinShadow;

    let faceShift = select(0.02, material.band.x, material.shade.w > 0.0);
    let faceSoftness = select(0.15, material.band.y, material.shade.w > 0.0);
    let threshold = clamp(0.50 - 0.46 * cosFront - faceShift * 0.35, 0.03, 0.96);
    let soft = clamp(faceSoftness * 0.45, 0.025, 0.09);
    return smoothstep(-soft, soft, field - threshold);
}

// Studio shadows keep the authored Toon hue but cap its linear luminance so key light still models form.
const studioToonShadowLuma = 0.55;
fn studio_toon_shadow(shadow: vec3<f32>) -> vec3<f32> {
    let luma = dot(shadow, vec3(0.2126, 0.7152, 0.0722));
    return shadow * min(1.0, studioToonShadowLuma / max(luma, 0.001));
}

fn skin_head_mask(world: vec3<f32>, role: u32) -> f32 {
    if role != 2u || frame.head.w <= 0.0 { return 0.0; }
    let rel = (world - frame.head.xyz) / frame.head.w;
    return (1.0 - smoothstep(1.02, 1.42, length(rel))) * smoothstep(-0.92, -0.58, dot(rel, frame.head_up.xyz));
}

fn smooth_head_normal(world: vec3<f32>, n: vec3<f32>, mask: f32) -> vec3<f32> {
    let strength = max(material.id.z, 0.90 * mask);
    if strength <= 0.0 || frame.head.w <= 0.0 { return n; }
    let axes = head_axes();
    let local = (world - frame.head.xyz) * axes;
    let proxy = axes * (local * vec3(1.0, 0.78, 1.12) - vec3(0.0, 0.0, frame.head.w * 0.25));
    return safe_unit(mix(n, safe_unit(proxy, n), strength), n);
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
    du: f32,
    roughSample: f32,
    sdfSample: f32,
    coordGrad: f32,
    variance: f32,
    toonShadow: vec3<f32>
) -> vec3<f32> {
    let roleCode = clamp(u32(material.id.y + 0.5), 0u, 15u);
    let n = shadingNormal;
    let skinHeadMask = skin_head_mask(world, roleCode);
    let faceWeight = select(skinHeadMask, 1.0, roleCode == 1u && frame.head.w > 0.0);
    let shapeNormal = smooth_head_normal(world, n, skinHeadMask);

    // Suppress shadow-map self-acne on the surfaces shaded by the facial SDF and fringe.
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
        let hairRelY = clamp(dot(world - frame.head.xyz, frame.head_up.xyz) / (frame.head.w * 2.4), -1.2, 0.8);
        let hairDepthTint = mix(vec3(0.88, 0.91, 0.97), vec3(1.05, 1.03, 1.00), clamp(hairRelY * 0.5 + 0.65, 0.0, 1.0));
        diffuse *= hairDepthTint;
    }

    let wrap = material.pbr.w;
    let shapeNdl = dot(shapeNormal, light);
    let diffuseCosine = max(0.0, (shapeNdl + wrap) / (1.0 + wrap));
    var diffuseResponse = vec3(diffuseCosine);
    var terminatorLit = diffuseCosine;

    // MMD's self-shadow shading: the terminator is saturate(3 N.L), and the Toon texture's bottom row is the
    // shadow color for both the terminator and cast shadows.
    let hasToon = material.maps.z != 0.0;
    let toonShade = studio_toon_shadow(toonShadow);
    let toonLit = clamp(3.0 * shapeNdl, 0.0, 1.0);
    let toonResponse = mix(toonShade, vec3(1.0), toonLit);
    var shadowTint = vec3(0.0);
    var toonOwned = false;
    let hasSdf = (u32(material.ambient.w) & 2u) != 0u;
    if material.policy.z != 0.0 {
        terminatorLit = mtoon_lit(shapeNdl);
    } else if hasSdf {
        let horizontal = (light * head_axes()).xz;
        let cosFront = horizontal.y / max(length(horizontal), 1e-5);
        let threshold = 1.0 - (cosFront * 0.5 + 0.5);
        let coord = sdfSample - threshold + material.band.x;
        let soft = max(material.band.y * 0.25, 0.02);
        let sdfLit = smoothstep(-soft, soft, coord);
        let shadeTint = select(select(vec3(0.86, 0.68, 0.70), toonShade, hasToon), material.shade.rgb, material.shade.w > 0.0);
        diffuseResponse = mix(shadeTint, vec3(1.0), sdfLit);
        terminatorLit = sdfLit;
        shadowTint = shadeTint;
        toonOwned = true;
    } else if faceWeight > 0.0 && frame.head.w > 0.0 {
        let sdfLit = analytic_face_sdf(world, light);
        let shadeTint = select(select(vec3(0.88, 0.71, 0.73), toonShade, hasToon), material.shade.rgb, material.shade.w > 0.0);
        let weight = select(0.92, material.shade.w, material.shade.w > 0.0);
        let faceResp = mix(vec3(diffuseCosine), mix(shadeTint, vec3(1.0), sdfLit), weight);
        var bodyResp = vec3(diffuseCosine);
        var bodyTerm = diffuseCosine;
        var bodyShadowTint = vec3(0.0);
        if material.shade.w > 0.0 {
            let coordinate = shapeNdl + material.band.x;
            let width = max(material.band.y, max(0.5 * coordGrad, 0.0001));
            bodyTerm = smoothstep(-width, width, coordinate);
            bodyResp = mix(bodyResp, mix(material.shade.rgb, vec3(1.0), bodyTerm), material.shade.w);
            bodyShadowTint = mix(vec3(0.0), material.shade.rgb, material.shade.w);
        } else if hasToon {
            bodyResp = toonResponse;
            bodyTerm = toonLit;
            bodyShadowTint = toonShade;
        }
        diffuseResponse = mix(bodyResp, faceResp, faceWeight);
        terminatorLit = mix(bodyTerm, sdfLit, faceWeight);
        shadowTint = mix(bodyShadowTint, mix(vec3(0.0), shadeTint, weight), faceWeight);
        toonOwned = true;
    } else if material.shade.w > 0.0 {
        let coordinate = shapeNdl + material.band.x;
        let width = max(material.band.y, max(0.5 * coordGrad, 0.0001));
        let lit = smoothstep(-width, width, coordinate);
        let toonResponse = mix(material.shade.rgb, vec3(1.0), lit);
        diffuseResponse = mix(diffuseResponse, toonResponse, material.shade.w);
        terminatorLit = lit;
        shadowTint = mix(vec3(0.0), material.shade.rgb, material.shade.w);
        toonOwned = true;
    } else if hasToon {
        diffuseResponse = toonResponse;
        terminatorLit = toonLit;
        shadowTint = toonShade;
        toonOwned = true;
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
            let hy = dot(frame.head_up.xyz, world - frame.head.xyz) / frame.head.w;
            eyeV = clamp((hy + 0.16) / 0.32, 0.0, 1.0);
        }
        let upperLid = smoothstep(0.54, 0.94, eyeV);
        let lidTint = mix(vec3(1.0), vec3(0.55, 0.58, 0.76), upperLid * 0.68);
        if isSclera {
            if material.policy.z == 0.0 {
                diffuseResponse = mix(vec3(0.88, 0.87, 0.94), vec3(1.0), 0.72 + 0.28 * diffuseCosine) * lidTint;
            }
        } else {
            if material.policy.z == 0.0 {
                diffuseResponse = mix(diffuseResponse, vec3(0.92), 0.48) * lidTint;
            }
            let baseLuma = dot(base, vec3(0.2126, 0.7152, 0.0722));
            let headroom = (1.0 - smoothstep(0.25, 0.85, baseLuma)) * (1.0 - 0.65 * material.finish.y);
            let lowerJewel = pow(1.0 - eyeV, 2.2) * (1.0 - upperLid);
            let irisBoost = material.finish.w;
            let causticDir = max(0.0, dot(normalize(vec3(-light.x, -light.y * 1.25, light.z)), rawNormal));
            eyeBonus += base * (lowerJewel + pow(causticDir, 2.8)) * irisBoost * headroom * frame.key.w;
            // Crisp dual cornea catchlights anchored to upper-left & secondary lower-right optical axes.
            let catchDir1 = normalize(view + normalize(light + vec3(-0.22, 0.32, -0.45)));
            let catchDir2 = normalize(view + normalize(light + vec3(0.26, -0.18, -0.50)));
            let glint1 = smoothstep(0.9966, 0.9990, dot(rawNormal, catchDir1)) * 0.46;
            let glint2 = smoothstep(0.9982, 0.9994, dot(rawNormal, catchDir2)) * 0.18;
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

    // Ramp-owned diffuse falls to its shadow tint inside cast shadows instead of to black.
    let castResponse = select(diffuseResponse * effectiveVis, mix(min(shadowTint, diffuseResponse), diffuseResponse, effectiveVis), toonOwned);
    let directBase = select(diffuse * castResponse, mtoon_color(diffuse, toonShadow, terminatorLit * effectiveVis), material.policy.z != 0.0);
    let directDiffuse = directBase * frame.key.w + subsurfaceGlow * mix(0.35, 1.0, effectiveVis) + eyeBonus;
    let hairHalo = kajiya_hair_specular(b, n, view, light, base, uv, du) * frame.key.w * effectiveVis;

    var sheenTerm = vec3(0.0);
    if material.sss.w > 0.0 {
        sheenTerm = material.sheenTint.rgb * charlie_sheen(nh, nv, max(nl, 0.001), roughness) * nl * material.sss.w * frame.key.w * effectiveVis;
    }

    let matte = roleCode == 2u || roleCode == 5u;
    let specScale = select(mix(select(1.0, 0.72, matte), 0.24, faceWeight), 0.055, roleCode == 3u);
    let reflScale = select(mix(1.0, 0.55, faceWeight), 0.08, roleCode == 3u);
    let direct = directDiffuse + (distribution * smith * fresnel * nl * 3.14159265 * specScale) * frame.key.w * effectiveVis + hairHalo + sheenTerm;
    let fill = diffuse_fill(diffuse, shapeNormal);
    let rim = base * (1.0 - material.pbr.y) * pow(1.0 - clamp(nv, 0.0, 1.0), 4.6)
            * smoothstep(-0.2, 0.55, dot(n, -light)) * frame.environment.y * (0.55 * 0.35) * reflScale;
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
    toonShadow: vec3<f32>,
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

struct TangentBasis { tbn: mat3x3<f32>, valid: bool, uv: vec2<f32> }

fn oriented_normal(v: Vertex, front: bool) -> vec3<f32> {
    return safe_unit(v.normal, vec3(0.0, 0.0, -1.0)) * select(-1.0, 1.0, front);
}

fn tangent_basis(v: Vertex, geomNormal: vec3<f32>, view: vec3<f32>, d: Derivatives) -> TangentBasis {
    let tbn = cotangent_frame(geomNormal, d);
    let detUv = d.uvDx.x * d.uvDy.y - d.uvDx.y * d.uvDy.x;
    let tbnValid = abs(detUv) > max(1e-20, 1e-4 * length(d.uvDx) * length(d.uvDy));

    var sampleUv = v.uv;
    if material.finish.w > 0.0 && tbnValid {
        let viewTS = vec3(dot(view, tbn[0]), dot(view, tbn[1]), max(dot(view, geomNormal), 0.25));
        sampleUv -= viewTS.xy / viewTS.z * (material.finish.w * 0.035);
    }
    return TangentBasis(tbn, tbnValid, sampleUv);
}

// Depth masks and geometry need UV derivatives but no shadow projection or lighting.
fn local_basis(v: Vertex, geomNormal: vec3<f32>) -> TangentBasis {
    let forward = vec3(-frame.camera.y * frame.camera.z, frame.camera.w, frame.camera.x * frame.camera.z);
    let eye = frame.focus.xyz - forward * frame.projection.x;
    let view = safe_unit(eye - v.world, -forward);
    let d = Derivatives(
        dpdx(v.world), dpdy(v.world),
        dpdx(v.uv), dpdy(v.uv),
        vec3(0.0), vec3(0.0), vec3(0.0), vec3(0.0)
    );
    return tangent_basis(v, geomNormal, view, d);
}

fn shading_normal(geomNormal: vec3<f32>, basis: TangentBasis) -> vec3<f32> {
    if (u32(material.ambient.w) & 1u) != 0u && material.finish.x > 0.0 {
        let sample = textureSample(normalMap, filtering, basis.uv).xyz * 2.0 - vec3(1.0);
        if basis.valid {
            let perturbed = vec3(sample.xy * material.finish.x, max(sample.z, 0.05));
            return safe_unit(basis.tbn * perturbed, geomNormal);
        }
    }
    return geomNormal;
}

// Uniform-flow derivative and implicit-LOD texture fetch stage; contains no discard so scene_opaque preserves Hardware Early-Z.
fn sample_fragment_inputs(v: Vertex, front: bool) -> SampledInputs {
    let geomNormal = oriented_normal(v, front);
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
    let basis = tangent_basis(v, geomNormal, view, d);
    let sampleUv = basis.uv;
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
    let normal = shading_normal(geomNormal, basis);
    var sdfSample = 0.5;
    if (mapMask & 2u) != 0u {
        let lightSide = (light * head_axes()).x;
        let sdfUv = vec2(select(sampleUv.x, 1.0 - sampleUv.x, lightSide < 0.0), sampleUv.y);
        sdfSample = textureSample(sdfMap, filtering, sdfUv).r;
    }

    let evalRole = clamp(u32(material.id.y + 0.5), 0u, 15u);
    let evalShapeNormal = smooth_head_normal(v.world, normal, skin_head_mask(v.world, evalRole));

    let ndl = dot(evalShapeNormal, light);
    // MMD Toon lookup: v = 0.5 - 0.5 * N.L; the bottom row is the authored shadow color.
    var toonSample = vec3(1.0);
    var toonShadow = vec3(1.0);
    if material.policy.z != 0.0 && material.maps.z != 0.0 {
        toonShadow = shade_sample(sampleUv);
    } else if material.maps.z != 0.0 {
        toonSample = textureSampleLevel(toonMap, filtering, vec2(0.5, clamp(0.5 - 0.5 * ndl, 0.0, 1.0)), 0.0).rgb;
        toonShadow = textureSampleLevel(toonMap, filtering, vec2(0.5, 1.0), 0.0).rgb;
    }
    let alpha = effective_alpha(texel.a);
    return SampledInputs(
        geomNormal, normal, view, light, d, basis.tbn, basis.valid, sampleUv,
        texel, sphereSample, toonSample, toonShadow, roughSample, sdfSample, coordGrad, ndl, evalRole, alpha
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
            rgb += s.sphereSample * material.matcapColor.rgb;
            let spaScale = select(1.0, 0.22, s.evalRole == 1u || s.evalRole == 2u);
            sphereAdd = s.sphereSample * select(vec3(spaScale), material.matcapColor.rgb, material.policy.z != 0.0);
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

    let visible = visibility(v.world, s.geomNormal, s.d);
    // Studio blends against the same shaded MToon color as the unprofiled path.
    if material.policy.z != 0.0 {
        let direct = mtoon_color(studioBase, s.toonShadow, mtoon_lit(s.ndl) * visible);
        rgb = direct * frame.key.w + diffuse_fill(studioBase, s.normal) + sphereAdd;
    }
    if material.finish.z != 0.0 {
        // Reuse fwidth(uv.x) from the uniform derivative stage, before alpha discard.
        let du = abs(s.d.uvDx.x) + abs(s.d.uvDy.x);
        rgb = studio_surface(
            s.geomNormal, s.normal, s.tbn, s.tbnValid, s.view, s.light,
            studioBase, rgb, sphereAdd, visible, v.world, s.sampleUv, du,
            s.roughSample, s.sdfSample, s.coordGrad, variance, s.toonShadow
        );
    } else if material.policy.z == 0.0 {
        let litFactor = smoothstep(-0.12, 0.38, s.ndl) * visible;
        let warmTerminator = vec3(1.0, 0.78, 0.76) * (4.0 * litFactor * (1.0 - litFactor)) * 0.065;
        let celShade = mix(vec3(0.72, 0.68, 0.78), vec3(1.01, 0.99, 0.98), litFactor);
        let lightScale = clamp(0.64 + 0.33 * frame.key.w, 0.0, 2.5);
        let rim = pow(1.0 - clamp(dot(s.normal, s.view), 0.0, 1.0), 4.4)
                * smoothstep(-0.2, 0.5, dot(s.normal, -s.light)) * frame.environment.y * (0.45 * 0.35);
        let softReflect = studio_reflection(s.normal, s.view, 0.48, vec3(0.03)) * 0.12;
        rgb = rgb * (celShade * lightScale + warmTerminator) + base * rim + softReflect;
    }
    return ShadeOutput(rgb, base * material.diffuse.rgb, s.alpha);
}

fn pick_value(v: Vertex) -> vec4<u32> {
    var ink = material.edge;
    if material.mtoon.z != 0.0 {
        ink.x *= select(0.0, clamp(v.edgeScale, 0.0, 1.0), material.mtoon.z >= 2.0 && material.mtoon.w > 0.0);
    }
    let edge = vec4<u32>(clamp(ink, vec4(0.0), vec4(1.0)) * 15.0 + vec4(0.5));
    let packedEdge = (edge.x << 12u) | (edge.y << 8u) | (edge.z << 4u) | edge.w;
    let role = clamp(u32(material.id.y + 0.5), 0u, 15u);
    let tint = u32(clamp(select(material.surface.y, material.shadeColor.w, material.mtoon.z >= 2.0), 0.0, 1.0) * 15.0 + 0.5);
    let matWord = (u32(material.id.x) + 1u) | (role << 8u) | (tint << 12u);
    return vec4(matWord, bitcast<u32>(v.height) & 65535u, bitcast<u32>(v.height) >> 16u, packedEdge);
}

@fragment fn mask_opaque_fragment() -> @location(0) vec4<f32> {
    return vec4(0.0);
}

@fragment fn mask_cutout_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let basis = local_basis(v, oriented_normal(v, front));
    let alpha = effective_alpha(textureSample(albedo, filtering, basis.uv).a);
    if (!front && material.surface.x == 0.0) || alpha < 0.995 { discard; }
    return vec4(0.0);
}

@fragment fn scene_opaque_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb, 1.0);
}

@fragment fn scene_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    if (!front && material.surface.x == 0.0) || s.alpha < material.policy.y { discard; }
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb, 1.0);
}

@fragment fn translucent_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    if (!front && material.surface.x == 0.0) || s.alpha <= 0.00392 || (material.policy.x == INFERRED && s.alpha >= 0.995) { discard; }
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb * out.alpha, out.alpha);
}

@fragment fn brow_alpha_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    if (!front && material.surface.x == 0.0) || s.alpha <= 0.05 || s.alpha >= 0.995 { discard; }
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb * out.alpha, out.alpha);
}

@fragment fn brow_bleed_fragment(v: Vertex, @builtin(front_facing) front: bool) -> @location(0) vec4<f32> {
    let s = sample_fragment_inputs(v, front);
    let seeThrough = clamp(material.maps.x, 0.0, 1.0);
    if !front || seeThrough <= 0.0 || s.alpha <= 0.05 || frame.head.w <= 0.0 { discard; }
    let viewGate = smoothstep(0.48, 0.92, dot(frame.headForward.xyz, s.view));
    let normalGate = smoothstep(0.10, 0.42, dot(s.geomNormal, s.view));
    let bleedAlpha = s.alpha * seeThrough * viewGate * normalGate;
    if bleedAlpha <= 0.004 { discard; }
    let out = shade_fragment_inputs(v, s);
    return vec4(out.rgb, bleedAlpha);
}

fn pack_normal(normal: vec3<f32>) -> u32 {
    // Projection uses positive distance. In view space +Z points back towards the camera.
    let n = normalize(camera_rotation(normal) * vec3(1.0, 1.0, -1.0));
    var oct = n.xy / dot(abs(n), vec3(1.0));
    if n.z < 0.0 {
        oct = (vec2(1.0) - abs(oct.yx)) * select(vec2(-1.0), vec2(1.0), oct >= vec2(0.0));
    }
    let bytes = vec2<u32>(round((oct * 0.5 + vec2(0.5)) * 255.0));
    return bytes.x | (bytes.y << 8u);
}

fn pick_fragment(v: Vertex, front: bool, texel: vec4<f32>) -> Fragment {
    let pick = pick_value(v);
    let role = (pick.x >> 8u) & 15u;
    let aux = select(0u, 1u, role == 3u || effective_alpha(texel.a) < 0.5)
            | select(0u, 2u, role == 1u) | select(0u, 4u, role == 4u)
            | select(0u, 8u, material.mtoon.z >= 2.0);
    let geomNormal = oriented_normal(v, front);
    let normal = shading_normal(geomNormal, local_basis(v, geomNormal));
    let unpremul = clamp(texel.rgb / max(texel.a, 0.00001) * material.morphMul.rgb + material.morphAdd.rgb, vec3(0.0), vec3(1.0));
    let base = clamp(mix(unpremul, decode_srgb(material.paint.rgb), material.paint.w) * material.diffuse.rgb, vec3(0.0), vec3(1.0));
    let srgb = select(base * 12.92, 1.055 * pow(base, vec3(1.0 / 2.4)) - vec3(0.055), base > vec3(0.0031308));
    let rgb = vec3<u32>(round(srgb * 255.0));
    let invW = pack2x16float(vec2(v.position.w, 0.0)) & 0xffffu;
    return Fragment(vec4(invW, pack_normal(normal), rgb.r | (rgb.g << 8u), rgb.b | (aux << 8u)), pick);
}

@fragment fn picking_opaque_fragment(v: Vertex, @builtin(front_facing) front: bool) -> Fragment {
    return pick_fragment(v, front, textureSample(albedo, filtering, v.uv));
}

@fragment fn picking_fragment(v: Vertex, @builtin(front_facing) front: bool) -> Fragment {
    // Preserve the independent hit test at the original UV, including for parallax materials.
    let texel = textureSample(albedo, filtering, v.uv);
    let result = pick_fragment(v, front, texel);
    let a = effective_alpha(texel.a);
    if (!front && material.surface.x == 0.0) || select(a <= 0.15, a < material.policy.y, material.policy.x == MASK) { discard; }
    return result;
}
