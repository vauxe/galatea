// Resolve HDR lighting, contact SSAO, silky bangs drop shadow, depth-offset razor rim light, bloom, AgX grading, and contours.
struct Frame {
    focus: vec4<f32>, camera: vec4<f32>, projection: vec4<f32>, viewport: vec4<f32>, floorLight: vec4<f32>,
    key: vec4<f32>, environment: vec4<f32>, shadowCenter: vec4<f32>, studio: vec4<f32>,
    head: vec4<f32>, headForward: vec4<f32>, post: vec4<f32>,
}
struct Options { columns: u32, rows: u32, reset: u32, reserved: u32 }
@group(0) @binding(0) var scene: texture_2d<f32>;
@group(0) @binding(1) var picking: texture_2d<u32>;
@group(0) @binding(3) var<uniform> options: Options;
@group(0) @binding(6) var<storage, read_write> resolved: array<vec2<u32>>;
@group(0) @binding(7) var bloomTex: texture_2d<f32>;
@group(0) @binding(8) var bloomSampler: sampler;
@group(0) @binding(10) var geometry: texture_2d<f32>;
@group(0) @binding(11) var<uniform> frame: Frame;
// Supersampled resolve output; `downsample` filters it into `resolved` at the requested size.
@group(0) @binding(12) var<storage, read_write> resolvedHigh: array<vec2<u32>>;
struct Resample { outSize: vec2<u32>, inSize: vec2<u32> }
@group(0) @binding(13) var<uniform> resample: Resample;

fn encode_srgb(c: vec3<f32>) -> vec3<f32> {
    let v = max(c, vec3(0.0));
    return select(v * 12.92, 1.055 * pow(v, vec3(1.0 / 2.4)) - vec3(0.055), v > vec3(0.0031308));
}

// AgX-inspired gamut-compressing filmic curve: preserves midtone saturation and smoothly desaturates bright highlights.
fn agx_contrast(x: vec3<f32>) -> vec3<f32> {
    let x2 = x * x;
    let x4 = x2 * x2;
    return 15.5 * x4 * x2 - 40.14 * x4 * x + 31.96 * x4 - 6.868 * x2 * x + 0.4298 * x2 + 0.1191 * x - 0.00232;
}

fn agx_tonemap(linearRgb: vec3<f32>) -> vec3<f32> {
    let inset = mat3x3<f32>(
        vec3(0.84247906, 0.04232824, 0.04237565),
        vec3(0.07843360, 0.87846864, 0.07843360),
        vec3(0.07922375, 0.07916613, 0.87914297)
    );
    let outset = mat3x3<f32>(
        vec3(1.1968790, -0.05289685, -0.05297163),
        vec3(-0.09802088, 1.1519031, -0.09804345),
        vec3(-0.09902975, -0.09896118, 1.1510737)
    );
    let v = max(inset * max(linearRgb, vec3(0.0)), vec3(1e-10));
    let minEv = -12.47393;
    let maxEv = 4.026069;
    let logEncoded = clamp((log2(v) - vec3(minEv)) / (maxEv - minEv), vec3(0.0), vec3(1.0));
    let curved = agx_contrast(logEncoded);
    return max(outset * pow(max(curved, vec3(0.0)), vec3(2.2)), vec3(0.0));
}

fn display_color(c: vec3<f32>) -> vec3<f32> {
    return agx_tonemap(max(c * frame.environment.w, vec3(0.0)));
}

fn background(pos: vec2<i32>, size: vec2<i32>) -> vec3<f32> {
    let p = vec2<f32>(pos);
    let dx = (p.x - f32(size.x) * 0.5) * frame.viewport.z / f32(size.y);
    let dy = p.y / f32(size.y);
    let halo = max(0.0, 1.0 - length(vec2(dx, dy - 0.4)));
    let base = vec3(0.025, 0.04, 0.07) + vec3(0.035, 0.055, 0.075) * halo;
    let shadowPos = vec2((p.x - frame.floorLight.x) * frame.viewport.z / (f32(size.y) * 0.19 * frame.viewport.w),
                         (p.y - frame.floorLight.y) / (f32(size.y) * 0.022 * frame.viewport.w));
    let shadow = 0.52 * exp(-2.0 * dot(shadowPos, shadowPos));
    let color = base * (1.0 - shadow);
    return select(color / 12.92, pow((color + vec3(0.055)) / 1.055, vec3(2.4)), color > vec3(0.04045));
}

const spiral8 = array<vec2<f32>, 8>(
    vec2(1.0, 0.0), vec2(-0.7071, 0.7071), vec2(0.0, -1.0), vec2(0.7071, 0.7071),
    vec2(-1.0, 0.0), vec2(0.7071, -0.7071), vec2(0.0, 1.0), vec2(-0.7071, -0.7071)
);

const bokeh8 = array<vec2<f32>, 8>(
    vec2(0.25000000, 0.00000000), vec2(-0.31929009, 0.29249588),
    vec2(0.04887247, -0.55687654), vec2(0.40244448, 0.52491756),
    vec2(-0.73853511, -0.13063646), vec2(0.69960493, -0.44503139),
    vec2(-0.23400416, 0.87048380), vec2(-0.44627131, -0.85926825)
);

fn linear_depth(invW: f32) -> f32 {
    return select(0.0, 1.0 / invW, invW > 1e-6);
}

fn view_light_dir2d() -> vec2<f32> {
    let light = normalize(frame.key.xyz);
    let lx = frame.camera.x * light.x + frame.camera.y * light.z;
    let lz = -frame.camera.y * light.x + frame.camera.x * light.z;
    let ly = frame.camera.z * light.y - frame.camera.w * lz;
    let dir2d = vec2(lx, -ly);
    let len2d = length(dir2d);
    return select(vec2(-0.6, -0.8), dir2d / max(len2d, 1e-4), len2d >= 1e-4);
}

// Halo-free horizon/symmetric pair contact ambient occlusion in view space.
fn contact_ao(pos: vec2<i32>, size: vec2<i32>, centerDepth: f32, ssScale: f32) -> f32 {
    if frame.post.x <= 0.0 || centerDepth <= 0.0 { return 1.0; }
    let modelScale = max(frame.projection.w, 1.0);
    let maxThickness = modelScale * 0.045;
    let minBias = centerDepth * 0.0025;
    let radiusPx = clamp(f32(size.y) * 0.018 * frame.viewport.w, 2.0 * ssScale, 14.0 * ssScale);
    var occlusion = 0.0;
    for (var i = 0u; i < 4u; i++) {
        let stepVec = spiral8[i] * radiusPx;
        let offsetA = vec2<i32>(round(stepVec));
        let pA = clamp(pos + offsetA, vec2(0), size - vec2(1));
        let pB = clamp(pos - offsetA, vec2(0), size - vec2(1));
        let mA = textureLoad(picking, pA, 0).x & 255u;
        let mB = textureLoad(picking, pB, 0).x & 255u;
        if mA != 0u && mB != 0u {
            let dA = linear_depth(textureLoad(geometry, pA, 0).r);
            let dB = linear_depth(textureLoad(geometry, pB, 0).r);
            let avg = 0.5 * (dA + dB);
            let concavity = centerDepth - avg;
            let span = max(abs(centerDepth - dA), abs(centerDepth - dB));
            if concavity > minBias && span < maxThickness {
                let falloff = 1.0 - smoothstep(maxThickness * 0.35, maxThickness, span);
                occlusion += smoothstep(minBias, minBias * 6.0, concavity) * falloff;
            }
        }
    }
    return clamp(1.0 - (occlusion * 0.25) * frame.post.x, 0.35, 1.0);
}

// 8-tap silky screen-space depth-offset bangs shadow cast cleanly onto face, skin, & eye surfaces.
fn hair_drop_shadow(pos: vec2<i32>, size: vec2<i32>, role: u32, centerDepth: f32, stepDir: vec2<f32>, ssScale: f32) -> f32 {
    if frame.post.z <= 0.0 || (role != 1u && role != 2u && role != 3u) || centerDepth <= 0.0 { return 0.0; }
    let maxOffsetPx = clamp(f32(size.y) * 0.030 * frame.viewport.w, 3.0 * ssScale, 24.0 * ssScale);
    let maxDepthGap = max(frame.projection.w, 1.0) * 0.24;
    let perp = vec2(-stepDir.y, stepDir.x);
    var hit = 0.0;
    for (var s = 1u; s <= 8u; s++) {
        let frac = f32(s) * 0.125;
        let lateral = select(-0.14, 0.14, (s & 1u) == 0u) * frac;
        let offsetVec = (stepDir * frac + perp * lateral) * maxOffsetPx;
        let samplePos = clamp(pos + vec2<i32>(round(offsetVec)), vec2(0), size - vec2(1));
        let otherPick = textureLoad(picking, samplePos, 0).x;
        let otherRole = (otherPick >> 8u) & 15u;
        if otherRole == 4u {
            let hairDepth = linear_depth(textureLoad(geometry, samplePos, 0).r);
            let gap = centerDepth - hairDepth;
            if gap > centerDepth * 0.001 && gap < maxDepthGap {
                hit += 0.18 * (1.0 - smoothstep(maxDepthGap * 0.50, maxDepthGap, gap));
            }
        }
    }
    return clamp(hit * frame.post.z, 0.0, 0.66);
}

// Depth-offset screen-space razor silhouette rim light (warm key sun rim + cool moonlight kick rim).
fn screen_space_rim(pos: vec2<i32>, size: vec2<i32>, role: u32, centerDepth: f32, baseAlbedo: vec3<f32>, stepDir: vec2<f32>, ssScale: f32) -> vec3<f32> {
    let rimStrength = frame.environment.y;
    if rimStrength <= 0.0 || role == 3u || centerDepth <= 0.0 { return vec3(0.0); }
    let logicalH = f32(size.y) / ssScale;
    let resScale = clamp(logicalH / 600.0, 0.75, 2.5);
    let offsetPx = max(1.6, 2.1 * resScale) * ssScale;
    let depthJump = max(frame.projection.w, 1.0) * 0.042;

    // Sample outward toward key light (warm sun rim) and opposite shadow side (cool cyan kick rim).
    let keyPos = clamp(pos + vec2<i32>(round(stepDir * offsetPx)), vec2(0), size - vec2(1));
    let kickPos = clamp(pos - vec2<i32>(round(stepDir * (offsetPx * 0.85))), vec2(0), size - vec2(1));

    let keyMat = textureLoad(picking, keyPos, 0).x & 255u;
    let kickMat = textureLoad(picking, kickPos, 0).x & 255u;
    let keyDepth = linear_depth(textureLoad(geometry, keyPos, 0).r);
    let kickDepth = linear_depth(textureLoad(geometry, kickPos, 0).r);

    let isKeyEdge = select(smoothstep(depthJump * 0.6, depthJump * 1.6, keyDepth - centerDepth), 1.0, keyMat == 0u);
    let isKickEdge = select(smoothstep(depthJump * 0.6, depthJump * 1.6, kickDepth - centerDepth) * 0.65, 1.0, kickMat == 0u);

    let roleGain = select(1.0, 0.55, role == 1u);
    let warmTint = mix(vec3(1.06, 0.95, 0.84), baseAlbedo * 1.35 + vec3(0.35), 0.42);
    let coolTint = mix(vec3(0.56, 0.85, 1.08), baseAlbedo * 1.25 + vec3(0.25), 0.38);
    let keyRim = warmTint * isKeyEdge * 1.15;
    let kickRim = coolTint * isKickEdge * 0.62;
    return (keyRim + kickRim) * rimStrength * roleGain;
}

@compute @workgroup_size(8, 8) fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    let pos = vec2<i32>(id.xy);
    let size = vec2<i32>(textureDimensions(scene));
    if any(pos >= size) { return; }

    let pick = textureLoad(picking, pos, 0);
    let material = pick.x & 255u;
    let role = (pick.x >> 8u) & 15u;
    let tintStrength = f32((pick.x >> 12u) & 15u) / 15.0;

    // Ordered MSAA pre-multiplied color buffer holds composited opaque + inverted-hull outlines + translucent layers.
    let colorSample = textureLoad(scene, pos, 0);
    let coverage = clamp(colorSample.a, 0.0, 1.0);
    var foreground = colorSample.rgb / max(coverage, 0.00001);

    let geomSample = textureLoad(geometry, pos, 0);
    let centerDepth = linear_depth(geomSample.r);
    let baseLinear = clamp(geomSample.gba, vec3(0.0), vec3(1.0));

    // Interior same-material subpixel luma-contrast tangent anti-aliasing smooths high-contrast cel terminators and catchlights without softening silhouettes.
    if material != 0u && frame.head.w > 0.0 && coverage > 0.95 && all(pos > vec2(0)) && all(pos < size - vec2(1)) {
        let pW = pos + vec2(-1, 0);
        let pE = pos + vec2(1, 0);
        let pN = pos + vec2(0, -1);
        let pS = pos + vec2(0, 1);
        let mW = textureLoad(picking, pW, 0).x & 255u;
        let mE = textureLoad(picking, pE, 0).x & 255u;
        let mN = textureLoad(picking, pN, 0).x & 255u;
        let mS = textureLoad(picking, pS, 0).x & 255u;
        if mW == material && mE == material && mN == material && mS == material {
            let invW = max(geomSample.r, 1e-6);
            let gW = textureLoad(geometry, pW, 0).r;
            let gE = textureLoad(geometry, pE, 0).r;
            let gN = textureLoad(geometry, pN, 0).r;
            let gS = textureLoad(geometry, pS, 0).r;
            let maxGap = max(max(abs(gW - invW), abs(gE - invW)), max(abs(gN - invW), abs(gS - invW)));
            if maxGap < invW * 0.008 {
                let sW = textureLoad(scene, pW, 0);
                let sE = textureLoad(scene, pE, 0);
                let sN = textureLoad(scene, pN, 0);
                let sS = textureLoad(scene, pS, 0);
                let cW = sW.rgb / max(sW.a, 0.00001);
                let cE = sE.rgb / max(sE.a, 0.00001);
                let cN = sN.rgb / max(sN.a, 0.00001);
                let cS = sS.rgb / max(sS.a, 0.00001);
                let lumaWeights = vec3(0.2126, 0.7152, 0.0722);
                let lC = dot(foreground, lumaWeights);
                let lW = dot(cW, lumaWeights);
                let lE = dot(cE, lumaWeights);
                let lN = dot(cN, lumaWeights);
                let lS = dot(cS, lumaWeights);
                let lMin = min(lC, min(min(lW, lE), min(lN, lS)));
                let lMax = max(lC, max(max(lW, lE), max(lN, lS)));
                let contrast = lMax - lMin;
                if contrast > max(0.035, lMax * 0.10) {
                    let subpix = clamp(abs(0.25 * (lW + lE + lN + lS) - lC) / max(contrast, 1e-4), 0.0, 0.75);
                    let edgeVert = abs(lN + lS - 2.0 * lC);
                    let edgeHorz = abs(lW + lE - 2.0 * lC);
                    let tangentAvg = select(0.5 * (cN + cS), 0.5 * (cW + cE), edgeVert >= edgeHorz);
                    foreground = mix(foreground, tangentAvg, 0.28 * subpix);
                }
            }
        }
    }

    let ssScale = max(1.0, f32(size.y) / f32(max(options.rows * 16u, 1u)));

    // Foreground-protected 8-tap Vogel disk portrait bokeh Depth-of-Field on distant rear hair/accessories in Close framing.
    if material != 0u && frame.head.w > 0.0 && centerDepth > 0.0 {
        let closeFactor = clamp((frame.projection.w * 0.465 - frame.projection.x) / max(frame.projection.w * 0.075, 0.01), 0.0, 1.0);
        if closeFactor > 0.0 {
            let forward = vec3(-frame.camera.y * frame.camera.z, frame.camera.w, frame.camera.x * frame.camera.z);
            let eye = frame.focus.xyz - forward * frame.projection.x;
            let focusDepth = dot(frame.head.xyz - eye, forward);
            let farStart = focusDepth + frame.head.w * 0.85;
            if centerDepth > farStart {
                let cocNorm = clamp((centerDepth - farStart) / max(frame.head.w * 2.1, 0.01), 0.0, 1.0);
                let logicalH = f32(size.y) / ssScale;
                let resScale = clamp(logicalH / 360.0, 0.65, 3.0);
                let radiusPx = cocNorm * closeFactor * 2.8 * resScale * ssScale;
                if radiusPx >= 0.45 {
                    var accRgb = foreground;
                    var accW = 1.0;
                    for (var s = 0u; s < 8u; s++) {
                        let tapPos = clamp(pos + vec2<i32>(round(bokeh8[s] * radiusPx)), vec2(0), size - vec2(1));
                        let tapMat = textureLoad(picking, tapPos, 0).x & 255u;
                        if tapMat != 0u {
                            let tapDepth = linear_depth(textureLoad(geometry, tapPos, 0).r);
                            if tapDepth > focusDepth + frame.head.w * 0.60 {
                                let tapCol = textureLoad(scene, tapPos, 0);
                                let tapCov = clamp(tapCol.a, 0.0, 1.0);
                                if tapCov > 0.15 {
                                    let w = 1.0 - 0.25 * dot(bokeh8[s], bokeh8[s]);
                                    accRgb += (tapCol.rgb / tapCov) * w;
                                    accW += w;
                                }
                            }
                        }
                    }
                    foreground = accRgb / accW;
                }
            }
        }
    }

    if material != 0u {
        let stepDir = view_light_dir2d();
        let ao = contact_ao(pos, size, centerDepth, ssScale);
        foreground *= ao;
        let hairShadow = hair_drop_shadow(pos, size, role, centerDepth, stepDir, ssScale);
        if hairShadow > 0.0 {
            foreground *= mix(vec3(1.0), vec3(0.74, 0.56, 0.61), hairShadow);
        }
        foreground += screen_space_rim(pos, size, role, centerDepth, baseLinear, stepDir, ssScale);
    }

    var bloomAdd = vec3(0.0);
    if frame.post.y > 0.0 && coverage > 0.0 {
        bloomAdd = textureSampleLevel(bloomTex, bloomSampler, (vec2<f32>(pos) + vec2(0.5)) / vec2<f32>(size), 0.0).rgb * frame.post.y;
    }
    let gradedFg = display_color(foreground + bloomAdd);
    let bgLinear = background(pos, size);
    var rgb = encode_srgb(gradedFg * coverage + bgLinear * (1.0 - coverage));

    // Crisp internal material/depth crease ink complementing 4x MSAA inverted-hull silhouette outlines.
    // Neighbors step by the supersampling scale so lines keep one grid sample of weight after downsampling.
    let strength = f32((pick.w >> 12u) & 15u) / 15.0;
    let inkStep = max(1, size.x / i32(max(options.columns * 8u, 1u)));
    if material != 0u && strength > 0.0 && all(pos >= vec2(inkStep)) && all(pos < size - vec2(inkStep)) {
        var silhouette = 0.0;
        var internal = 0.0;
        let center = max(geomSample.r, 0.000001);
        let directions = array<vec2<i32>, 8>(
            vec2(-1, 0), vec2(1, 0), vec2(0, -1), vec2(0, 1),
            vec2(-1, -1), vec2(1, -1), vec2(-1, 1), vec2(1, 1)
        );
        for (var i = 0u; i < 8u; i++) {
            let direction = directions[i] * inkStep;
            let weight = select(0.7071, 1.0, i < 4u);
            let other = textureLoad(picking, pos + direction, 0).x & 255u;
            if other == 0u {
                silhouette = max(silhouette, weight);
            } else if i < 4u && other != material {
                let opposite = textureLoad(picking, pos - direction, 0).x & 255u;
                if opposite == material {
                    let neighbor = textureLoad(geometry, pos + direction, 0).r;
                    let previous = textureLoad(geometry, pos - direction, 0).r;
                    let gap = (center - neighbor) - abs(center - previous);
                    internal = max(internal, smoothstep(center * 0.003, center * 0.010, gap));
                }
            }
        }
        let authoredEdge = vec3(f32((pick.w >> 8u) & 15u), f32((pick.w >> 4u) & 15u), f32(pick.w & 15u)) / 15.0;
        let baseSrgb = encode_srgb(baseLinear);
        let luma = dot(baseSrgb, vec3(0.299, 0.587, 0.114));
        let saturated = clamp(mix(vec3(luma), baseSrgb, 1.55) * 0.36, vec3(0.03), vec3(0.65));
        let edge = mix(authoredEdge, mix(authoredEdge, saturated, 0.80), tintStrength);
        let amount = max(0.58 * silhouette, 0.34 * internal * smoothstep(0.5, 1.0, coverage)) * strength * coverage;
        rgb = mix(rgb, edge, amount);
    }
    let c = vec3<u32>(clamp(rgb, vec3(0.0), vec3(1.0)) * 255.0 + vec3(0.5));
    resolvedHigh[id.y * u32(size.x) + id.x] = vec2(c.x | (c.y << 8u) | (c.z << 16u) | (material << 24u), pick.y | (pick.z << 16u));
}

fn decode_word(word: u32) -> vec3<f32> {
    let c = vec3<f32>(vec3(word & 255u, (word >> 8u) & 255u, (word >> 16u) & 255u)) / 255.0;
    return select(c / 12.92, pow((c + vec3(0.055)) / 1.055, vec3(2.4)), c > vec3(0.04045));
}

// Area-filters supersampled resolve output in linear light with exact fractional texel coverage on downsampled
// axes and linear interpolation on upsampled axes. Picking takes the covered sample nearest the center.
@compute @workgroup_size(8, 8) fn downsample(@builtin(global_invocation_id) id: vec3<u32>) {
    let outSize = resample.outSize;
    let inSize = resample.inSize;
    if any(id.xy >= outSize) { return; }
    if all(outSize == inSize) {
        resolved[id.y * outSize.x + id.x] = resolvedHigh[id.y * inSize.x + id.x];
        return;
    }
    let scale = vec2<f32>(inSize) / vec2<f32>(outSize);
    let center = (vec2<f32>(id.xy) + vec2(0.5)) * scale;
    let nearest = min(vec2<u32>(center), inSize - vec2(1u));
    var pickWord = resolvedHigh[nearest.y * inSize.x + nearest.x];
    var bestMaterial = pickWord.x >> 24u;

    let upX = outSize.x > inSize.x;
    let upY = outSize.y > inSize.y;
    let f0 = vec2<f32>(id.xy) * scale;
    let f1 = vec2<f32>(id.xy + vec2(1u)) * scale;
    let p = clamp(center - vec2(0.5), vec2(0.0), vec2<f32>(inSize - vec2(1u)));
    let p0 = vec2<u32>(p);
    let t = p - vec2<f32>(p0);

    let loX = select(min(u32(floor(f0.x)), inSize.x - 1u), p0.x, upX);
    let hiX = select(min(max(loX + 1u, u32(ceil(f1.x))), inSize.x), min(p0.x + 2u, inSize.x), upX);
    let loY = select(min(u32(floor(f0.y)), inSize.y - 1u), p0.y, upY);
    let hiY = select(min(max(loY + 1u, u32(ceil(f1.y))), inSize.y), min(p0.y + 2u, inSize.y), upY);

    var bestDistance = 1e30;
    var sum = vec3(0.0);
    var weightSum = 0.0;
    for (var y = loY; y < hiY; y++) {
        let wy = select(
            max(0.0, min(f1.y, f32(y + 1u)) - max(f0.y, f32(y))),
            select(t.y, 1.0 - t.y, y == loY),
            upY
        );
        if wy <= 0.0 { continue; }
        for (var x = loX; x < hiX; x++) {
            let wx = select(
                max(0.0, min(f1.x, f32(x + 1u)) - max(f0.x, f32(x))),
                select(t.x, 1.0 - t.x, x == loX),
                upX
            );
            let w = wx * wy;
            if w <= 0.0 { continue; }
            let word = resolvedHigh[y * inSize.x + x];
            sum += decode_word(word.x) * w;
            weightSum += w;
            if !upX && !upY {
                let material = word.x >> 24u;
                let offset = vec2<f32>(f32(x), f32(y)) + vec2(0.5) - center;
                let distance = dot(offset, offset);
                if material != 0u && distance < bestDistance {
                    bestDistance = distance;
                    bestMaterial = material;
                    pickWord = word;
                }
            }
        }
    }
    let rgb = encode_srgb(sum / max(weightSum, 1e-6));
    let c = vec3<u32>(clamp(rgb, vec3(0.0), vec3(1.0)) * 255.0 + vec3(0.5));
    resolved[id.y * outSize.x + id.x] = vec2(c.x | (c.y << 8u) | (c.z << 16u) | (bestMaterial << 24u), pickWord.y);
}
