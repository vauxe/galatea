// Multi-level HDR bloom: a dual-filter downsample chain extracts highlights, then a tent upsample accumulates levels.
struct BloomParams {
    texelAndValue: vec4<f32>, // xy = source texel size, z = threshold (down) or output scale (up), w = extract pass
}
@group(0) @binding(0) var sourceTex: texture_2d<f32>;
@group(0) @binding(1) var linearSampler: sampler;
@group(0) @binding(2) var<uniform> params: BloomParams;
@group(0) @binding(3) var baseTex: texture_2d<f32>;

struct FullscreenVertex {
    @builtin(position) position: vec4<f32>,
    @location(0) uv: vec2<f32>,
}

@vertex fn bloom_vertex(@builtin(vertex_index) idx: u32) -> FullscreenVertex {
    let x = select(-1.0, 3.0, idx == 1u);
    let y = select(-1.0, 3.0, idx == 2u);
    let uv = vec2(x * 0.5 + 0.5, 0.5 - y * 0.5);
    return FullscreenVertex(vec4(x, y, 0.0, 1.0), uv);
}

fn soft_threshold(c: vec3<f32>, threshold: f32) -> vec3<f32> {
    let brightness = max(c.r, max(c.g, c.b));
    let knee = threshold * 0.5 + 0.0001;
    let soft = clamp(brightness - threshold + knee, 0.0, 2.0 * knee);
    let quadratic = (soft * soft) / (4.0 * knee);
    let contribution = max(quadratic, brightness - threshold) / max(brightness, 0.0001);
    // Clamp fireflies to preserve smooth anime halo gradients.
    return min(c * contribution, vec3(8.0));
}

fn tap(uv: vec2<f32>) -> vec3<f32> {
    let c = textureSampleLevel(sourceTex, linearSampler, uv, 0.0).rgb;
    return select(c, soft_threshold(c, params.texelAndValue.z), params.texelAndValue.w > 0.5);
}

// Dual-filter downsample: the center plus four diagonal bilinear taps one source texel away.
@fragment fn bloom_down(v: FullscreenVertex) -> @location(0) vec4<f32> {
    let o = params.texelAndValue.xy;
    let sum = tap(v.uv) * 4.0
        + tap(v.uv + vec2(-o.x, -o.y)) + tap(v.uv + vec2(o.x, -o.y))
        + tap(v.uv + vec2(-o.x, o.y)) + tap(v.uv + vec2(o.x, o.y));
    return vec4(sum / 8.0, 1.0);
}

// 3x3 tent upsample of the smaller level added to this level's downsample.
@fragment fn bloom_up(v: FullscreenVertex) -> @location(0) vec4<f32> {
    let o = params.texelAndValue.xy;
    var sum = textureSampleLevel(sourceTex, linearSampler, v.uv, 0.0).rgb * 4.0;
    sum += (textureSampleLevel(sourceTex, linearSampler, v.uv + vec2(-o.x, 0.0), 0.0).rgb
          + textureSampleLevel(sourceTex, linearSampler, v.uv + vec2(o.x, 0.0), 0.0).rgb
          + textureSampleLevel(sourceTex, linearSampler, v.uv + vec2(0.0, -o.y), 0.0).rgb
          + textureSampleLevel(sourceTex, linearSampler, v.uv + vec2(0.0, o.y), 0.0).rgb) * 2.0;
    sum += textureSampleLevel(sourceTex, linearSampler, v.uv + vec2(-o.x, -o.y), 0.0).rgb
         + textureSampleLevel(sourceTex, linearSampler, v.uv + vec2(o.x, -o.y), 0.0).rgb
         + textureSampleLevel(sourceTex, linearSampler, v.uv + vec2(-o.x, o.y), 0.0).rgb
         + textureSampleLevel(sourceTex, linearSampler, v.uv + vec2(o.x, o.y), 0.0).rgb;
    let base = textureSampleLevel(baseTex, linearSampler, v.uv, 0.0).rgb;
    return vec4((base + sum / 16.0) * params.texelAndValue.z, 1.0);
}
