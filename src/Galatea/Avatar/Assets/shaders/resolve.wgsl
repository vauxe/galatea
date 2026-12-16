// Grade spatial HDR with bloom, apply crease ink and composite over the terminal backdrop.
@group(0) @binding(0) var spatialHdr: texture_2d<f32>;
@group(0) @binding(1) var picking: texture_2d<u32>;
@group(0) @binding(6) var<storage, read_write> resolved: array<vec2<u32>>;
@group(0) @binding(7) var bloomTex: texture_2d<f32>;
@group(0) @binding(8) var bloomSampler: sampler;
@group(0) @binding(9) var charLut: texture_3d<f32>;
@group(0) @binding(10) var geometry: texture_2d<u32>;
@group(0) @binding(11) var<uniform> frame: Frame;
// Supersampled resolve output; `downsample` filters it into `resolved` at the requested size.
@group(0) @binding(12) var<storage, read_write> resolvedHigh: array<vec2<u32>>;
struct Resample { outSize: vec2<u32>, inSize: vec2<u32> }
@group(0) @binding(13) var<uniform> resample: Resample;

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

// Map luminance with a unit-slope shoulder. Only out-of-gamut colors lose chroma,
// along the line to neutral gray at the same display luminance.
fn character_tonemap(rgb: vec3<f32>) -> vec3<f32> {
    let k = 0.65;
    let y = dot(rgb, vec3(0.2126, 0.7152, 0.0722));
    var mapped = rgb;
    var luma = y;
    if y > k {
        luma = 1.0 - (1.0 - k) * exp(-(y - k) / (1.0 - k));
        mapped *= luma / y;
    }
    let peak = max(mapped.r, max(mapped.g, mapped.b));
    if peak > 1.0 {
        return mix(vec3(luma), mapped, (1.0 - luma) / (peak - luma));
    }
    return mapped;
}

// ACEScct, normalized to the [0, 16] cube and sampled between texel centers.
fn character_lut(rgb: vec3<f32>) -> vec3<f32> {
    let black = 0.072905534;
    let white = (4.0 + 9.72) / 17.52;
    let code = select(10.54023774 * rgb + vec3(black),
                      (log2(max(rgb, vec3(0.0078125))) + vec3(9.72)) / 17.52,
                      rgb > vec3(0.0078125));
    let shaped = clamp((code - vec3(black)) / (white - black), vec3(0.0), vec3(1.0));
    let uvw = (shaped * 31.0 + vec3(0.5)) / 32.0;
    return textureSampleLevel(charLut, bloomSampler, uvw, 0.0).rgb;
}

fn display_color(c: vec3<f32>) -> vec3<f32> {
    let exposed = max(c * frame.environment.w, vec3(0.0));
    if frame.post.w == 1.0 { return agx_tonemap(exposed); }
    if frame.post.w == 2.0 { return character_lut(exposed); }
    return character_tonemap(exposed);
}

@compute @workgroup_size(8, 8) fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    let pos = vec2<i32>(id.xy);
    let size = vec2<i32>(textureDimensions(spatialHdr));
    if any(pos >= size) { return; }

    let pick = textureLoad(picking, pos, 0);
    let material = pick.x & 255u;
    let tintStrength = f32((pick.x >> 12u) & 15u) / 15.0;

    let sample = textureLoad(spatialHdr, pos, 0);
    let coverage = clamp(sample.a, 0.0, 1.0);
    let foreground = sample.rgb / max(coverage, 0.00001);
    let ssScale = frame.viewport.z;
    let outputKind = output_kind();
    let glow = (options.flags & FLAG_OUTER_GLOW) != 0u && coverage < 1.0;
    let bloomGain = select(select(0.45, 0.55, outputKind == OUTPUT_SIXEL), 1.0, outputKind == OUTPUT_KITTY);
    var bloomSample = vec3(0.0);
    if frame.post.y > 0.0 && (coverage > 0.0 || glow) {
        let uv = (vec2<f32>(pos) + vec2(0.5)) / vec2<f32>(size);
        bloomSample = textureSampleLevel(bloomTex, bloomSampler, uv, 0.0).rgb;
    }
    var gradedFg = vec3(0.0);
    if coverage > 0.0 {
        gradedFg = display_color(foreground + bloomSample * (frame.post.y * bloomGain));
    }

    // Crisp internal material/depth crease ink complementing 4x MSAA inverted-hull silhouette outlines.
    // Neighbors step by the supersampling scale so lines keep one grid sample of weight after downsampling.
    // The authored strength nibble already includes the interpolated outline mask.
    let strength = f32((pick.w >> 12u) & 15u) / 15.0;
    let inkStep = max(1, i32(floor(ssScale + 0.5)));
    if material != 0u && strength > 0.0 && all(pos >= vec2(inkStep)) && all(pos < size - vec2(inkStep)) {
        var internal = 0.0;
        let geomSample = textureLoad(geometry, pos, 0);
        let center = max(geometry_inv_w(geomSample), 0.000001);
        let directions = array<vec2<i32>, 4>(vec2(-1, 0), vec2(1, 0), vec2(0, -1), vec2(0, 1));
        for (var i = 0u; i < 4u; i++) {
            let direction = directions[i] * inkStep;
            let other = textureLoad(picking, pos + direction, 0).x & 255u;
            if other != 0u && other != material {
                let opposite = textureLoad(picking, pos - direction, 0).x & 255u;
                if opposite == material {
                    let neighbor = geometry_inv_w(textureLoad(geometry, pos + direction, 0));
                    let previous = geometry_inv_w(textureLoad(geometry, pos - direction, 0));
                    let gap = (center - neighbor) - abs(center - previous);
                    internal = max(internal, smoothstep(center * 0.003, center * 0.010, gap));
                }
            }
        }
        if internal > 0.0 {
            let authoredEdge = vec3(f32((pick.w >> 8u) & 15u), f32((pick.w >> 4u) & 15u), f32(pick.w & 15u)) / 15.0;
            let baseSrgb = encode_srgb(geometry_base(geomSample));
            let luma = dot(baseSrgb, vec3(0.299, 0.587, 0.114));
            let saturated = clamp(mix(vec3(luma), baseSrgb, 1.55) * 0.36, vec3(0.03), vec3(0.65));
            var edge = mix(authoredEdge, mix(authoredEdge, saturated, 0.80), tintStrength);
            if (geometry_aux(geomSample) & 8u) != 0u {
                edge = encode_srgb(authoredEdge * mix(vec3(1.0), gradedFg, tintStrength));
            }
            let amount = 0.34 * internal * smoothstep(0.5, 1.0, coverage) * strength;
            gradedFg = srgb_to_linear(mix(encode_srgb(gradedFg), edge, amount));
        }
    }
    let paper = unpack_linear(options.backdrop_rgb);
    if options.color_mode == 1u && options.mode == 0u && coverage > 0.0 {
        gradedFg = mono_ramp(linear_to_lab(gradedFg).x);
    }
    var bgLit = paper;
    if glow && frame.post.y > 0.0 {
        let bloomOut = clamp(bloomSample * frame.post.y * 0.58, vec3(0.0), vec3(0.65));
        var lift = display_color(bloomOut);
        if options.color_mode == 1u {
            lift = vec3(dot(lift, vec3(0.2126, 0.7152, 0.0722)));
        }
        bgLit = paper + (vec3(1.0) - paper) * lift;
    }
    // Pixel and Braille use picking coverage to build their own edge matte.
    let alpha = select(coverage, select(0.0, 1.0, material != 0u), options.mode != 0u);
    let finalLinear = mix(bgLit, gradedFg, alpha);
    let rgb = encode_srgb(finalLinear);
    let c = vec3<u32>(clamp(rgb, vec3(0.0), vec3(1.0)) * 255.0 + vec3(0.5));
    // Coverage, outlines and outer glow are color only. Hit data always comes from the independent pass.
    let worldY = select(0u, pick.y | (pick.z << 16u), material != 0u);
    resolvedHigh[id.y * u32(size.x) + id.x] = vec2(c.x | (c.y << 8u) | (c.z << 16u) | (material << 24u), worldY);
}

fn decode_word(word: u32) -> vec3<f32> {
    return srgb_to_linear(source_rgb(word));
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
    // Keep the footprint in integer units of 1/outSize. Rounding a fractional
    // scale must never give a texel outside the pixel a tiny weight and a hit.
    let start = id.xy * inSize;
    let end = start + inSize;
    let center = vec2<f32>(start + end) / vec2<f32>(2u * outSize);
    let nearest = (start + end) / (2u * outSize);
    var pickWord = resolvedHigh[nearest.y * inSize.x + nearest.x];
    var bestMaterial = pickWord.x >> 24u;

    let up = outSize > inSize;
    let p = clamp(center - vec2(0.5), vec2(0.0), vec2<f32>(inSize - vec2(1u)));
    let p0 = vec2<u32>(p);
    let t = p - vec2<f32>(p0);

    let lo = select(start / outSize, p0, up);
    let hi = select((end + outSize - vec2(1u)) / outSize, min(p0 + vec2(2u), inSize), up);

    var bestDistance = 1e30;
    var sum = vec3(0.0);
    var weightSum = 0.0;
    for (var y = lo.y; y < hi.y; y++) {
        let wy = select(
            f32(min(end.y, (y + 1u) * outSize.y) - max(start.y, y * outSize.y)),
            select(t.y, 1.0 - t.y, y == lo.y),
            up.y
        );
        if wy <= 0.0 { continue; }
        for (var x = lo.x; x < hi.x; x++) {
            let wx = select(
                f32(min(end.x, (x + 1u) * outSize.x) - max(start.x, x * outSize.x)),
                select(t.x, 1.0 - t.x, x == lo.x),
                up.x
            );
            let w = wx * wy;
            if w <= 0.0 { continue; }
            let word = resolvedHigh[y * inSize.x + x];
            if options.mode == 0u || (word.x >> 24u) != 0u {
                sum += decode_word(word.x) * w;
                weightSum += w;
            }
            if !any(up) {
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
    let rgb = encode_srgb(select(unpack_linear(options.backdrop_rgb), sum / max(weightSum, 1e-6), weightSum > 0.0));
    let c = vec3<u32>(clamp(rgb, vec3(0.0), vec3(1.0)) * 255.0 + vec3(0.5));
    resolved[id.y * outSize.x + id.x] = vec2(c.x | (c.y << 8u) | (c.z << 16u) | (bestMaterial << 24u), select(0u, pickWord.y, bestMaterial != 0u));
}
