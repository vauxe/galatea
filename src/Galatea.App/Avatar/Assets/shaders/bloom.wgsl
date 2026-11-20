// Half-resolution separable HDR bloom extraction and 9-tap bilinear tent/Gaussian blur.
struct BloomParams {
    texelAndDir: vec4<f32>, // xy = step direction in UV, z = threshold, w = isExtractPass
}
@group(0) @binding(0) var sourceTex: texture_2d<f32>;
@group(0) @binding(1) var linearSampler: sampler;
@group(0) @binding(2) var<uniform> params: BloomParams;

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

@fragment fn bloom_fragment(v: FullscreenVertex) -> @location(0) vec4<f32> {
    let stepUv = params.texelAndDir.xy;
    if params.texelAndDir.w > 0.5 {
        // Dual-filter 5-tap downsample + soft HDR highlight extraction + horizontal spread.
        let o = stepUv;
        let c0 = soft_threshold(textureSampleLevel(sourceTex, linearSampler, v.uv, 0.0).rgb, params.texelAndDir.z);
        let c1 = soft_threshold(textureSampleLevel(sourceTex, linearSampler, v.uv - o * 1.3846154, 0.0).rgb, params.texelAndDir.z);
        let c2 = soft_threshold(textureSampleLevel(sourceTex, linearSampler, v.uv + o * 1.3846154, 0.0).rgb, params.texelAndDir.z);
        let c3 = soft_threshold(textureSampleLevel(sourceTex, linearSampler, v.uv - o * 3.2307692, 0.0).rgb, params.texelAndDir.z);
        let c4 = soft_threshold(textureSampleLevel(sourceTex, linearSampler, v.uv + o * 3.2307692, 0.0).rgb, params.texelAndDir.z);
        let sum = c0 * 0.22702703 + (c1 + c2) * 0.31621622 + (c3 + c4) * 0.07027027;
        return vec4(sum, 1.0);
    }
    let c0 = textureSampleLevel(sourceTex, linearSampler, v.uv, 0.0).rgb;
    let c1 = textureSampleLevel(sourceTex, linearSampler, v.uv - stepUv * 1.3846154, 0.0).rgb;
    let c2 = textureSampleLevel(sourceTex, linearSampler, v.uv + stepUv * 1.3846154, 0.0).rgb;
    let c3 = textureSampleLevel(sourceTex, linearSampler, v.uv - stepUv * 3.2307692, 0.0).rgb;
    let c4 = textureSampleLevel(sourceTex, linearSampler, v.uv + stepUv * 3.2307692, 0.0).rgb;
    let sum = c0 * 0.22702703 + (c1 + c2) * 0.31621622 + (c3 + c4) * 0.07027027;
    return vec4(sum, 1.0);
}
