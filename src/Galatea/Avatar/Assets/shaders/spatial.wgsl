// Single-sample, premultiplied scene HDR. No storage buffer or multisampled texture reads.
@group(0) @binding(0) var scene: texture_2d<f32>;
@group(0) @binding(1) var picking: texture_2d<u32>;
@group(0) @binding(10) var geometry: texture_2d<u32>;
@group(0) @binding(11) var<uniform> frame: Frame;

@vertex fn spatial_vertex(@builtin(vertex_index) index: u32) -> @builtin(position) vec4<f32> {
    return vec4(select(-1.0, 3.0, index == 1u), select(-1.0, 3.0, index == 2u), 0.0, 1.0);
}

const axes = array<vec2<f32>, 4>(
    vec2(1.0, 0.0), vec2(0.0, 1.0), vec2(0.7071, 0.7071), vec2(-0.7071, 0.7071)
);

const bokeh8 = array<vec2<f32>, 8>(
    vec2(0.25000000, 0.00000000), vec2(-0.31929009, 0.29249588),
    vec2(0.04887247, -0.55687654), vec2(0.40244448, 0.52491756),
    vec2(-0.73853511, -0.13063646), vec2(0.69960493, -0.44503139),
    vec2(-0.23400416, 0.87048380), vec2(-0.44627131, -0.85926825)
);

fn linear_depth(invW: f32) -> f32 {
    return select(0.0, 1.0 / max(invW, 1e-6), invW > 1e-6);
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

fn depth_at(pos: vec2<i32>) -> f32 {
    return linear_depth(geometry_inv_w(textureLoad(geometry, pos, 0)));
}

// Unproject each opposing pair into the same +Z-towards-camera space as the normal.
// Require both depth concavity and a sample above the tangent plane, even on steep slopes.
fn contact_ao(pos: vec2<i32>, size: vec2<i32>, centerDepth: f32, ray: vec3<f32>,
              pixelStep: vec2<f32>, n: vec3<f32>, aux: u32) -> f32 {
    if frame.post.x <= 0.0 || (aux & 1u) != 0u { return 1.0; }
    let maxThickness = max(frame.projection.w, 1.0) * 0.045;
    let bias = centerDepth * 0.0015;
    let ssScale = frame.viewport.z;
    let radiusPx = clamp(f32(size.y) * 0.018 * frame.viewport.w, 2.0 * ssScale, 14.0 * ssScale);
    let pairs = select(4u, 2u, (options.flags & FLAG_SOFTWARE) != 0u);
    var occlusion = 0.0;
    for (var i = 0u; i < pairs; i++) {
        let offset = vec2<i32>(round(axes[i] * radiusPx));
        if any(pos < abs(offset)) || any(pos + abs(offset) >= size) { continue; }
        let a = depth_at(pos + offset);
        let b = depth_at(pos - offset);
        let span = max(abs(centerDepth - a), abs(centerDepth - b));
        let concavity = centerDepth - 0.5 * (a + b);
        if min(a, b) > 0.0 && concavity > bias && span < maxThickness {
            let shift = vec3(vec2<f32>(offset) * pixelStep, 0.0);
            let aboveA = dot(n, ray * (a - centerDepth) + shift * a);
            let aboveB = dot(n, ray * (b - centerDepth) - shift * b);
            let plane = smoothstep(bias, bias * 4.0, max(aboveA, aboveB));
            let falloff = 1.0 - smoothstep(maxThickness * 0.35, maxThickness, span);
            occlusion += plane * smoothstep(bias, bias * 6.0, concavity) * falloff;
        }
    }
    let gain = select(1.0, 0.22, (aux & 2u) != 0u);
    return clamp(1.0 - occlusion / f32(pairs) * frame.post.x * gain, 0.35, 1.0);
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
        let other = textureLoad(geometry, samplePos, 0);
        if (geometry_aux(other) & 4u) != 0u {
            let hairDepth = linear_depth(geometry_inv_w(other));
            let gap = centerDepth - hairDepth;
            if gap > centerDepth * 0.001 && gap < maxDepthGap {
                hit += 0.18 * (1.0 - smoothstep(maxDepthGap * 0.50, maxDepthGap, gap));
            }
        }
    }
    return clamp(hit * frame.post.z, 0.0, 0.66);
}

fn directional_rim(pos: vec2<i32>, size: vec2<i32>, centerDepth: f32, ray: vec3<f32>,
                   n: vec3<f32>, geom: vec4<u32>, light: vec2<f32>) -> vec3<f32> {
    let aux = geometry_aux(geom);
    if frame.environment.y <= 0.0 || (aux & 1u) != 0u { return vec3(0.0); }
    let grazing = 1.0 - smoothstep(0.16, 0.86, abs(dot(n, normalize(-ray))));
    if grazing <= 0.0 { return vec3(0.0); }
    let outward = vec2(n.x, -n.y);
    let len = length(outward);
    let dir = select(light, outward / max(len, 1e-4), len > 0.008);
    // Project a model-relative width through the current vertical FOV. Bound it in grid pixels.
    let modelScale = max(frame.projection.w, 1.0);
    let projected = 0.5 * f32(size.y) * frame.studio.w * modelScale / centerDepth;
    // A narrower, softer rim on 8x16 cell grids prevents 1-px bright spikes from introducing a third color per cell.
    let cells = output_kind() < OUTPUT_KITTY;
    let software = (options.flags & FLAG_SOFTWARE) != 0u;
    let maxWidth = select(5.0, 2.0, cells);
    let radius = clamp(projected * 0.0016, 1.25 * frame.viewport.z, maxWidth * frame.viewport.z);
    let jump = modelScale * 0.042;
    let taps = select(4u, 2u, software);
    let internalGain = select(1.0, select(0.40, 0.20, software), cells);
    var edge = 0.0;
    for (var i = 1u; i <= taps; i++) {
        let offset = dir * max(1.0, radius * f32(i) / f32(taps));
        let neighbor = clamp(pos + vec2<i32>(round(offset)), vec2(0), size - vec2(1));
        let depth = depth_at(neighbor);
        edge += select(internalGain * smoothstep(jump * 0.6, jump * 1.6, depth - centerDepth), 1.0, depth == 0.0);
    }
    let base = geometry_base(geom);
    let warm = mix(vec3(1.06, 0.95, 0.84), base * 1.35 + vec3(0.35), 0.42);
    let cool = mix(vec3(0.56, 0.85, 1.08), base * 1.25 + vec3(0.25), 0.38);
    let alignment = smoothstep(-0.55, 0.65, dot(dir, light));
    let cellGain = select(1.0, select(0.45, 0.22, software), cells);
    let gain = select(1.0, 0.45, (aux & 2u) != 0u) * cellGain;
    return mix(cool * 0.62, warm * 1.15, alignment) * (edge / f32(taps)) * grazing * frame.environment.y * gain;
}

fn straight_color(pos: vec2<i32>) -> vec3<f32> {
    let sample = textureLoad(scene, pos, 0);
    return sample.rgb / max(sample.a, 0.00001);
}

// Keep the filter inside a continuous surface. Cell fitting works on the 8x16 grid,
// so measure contrast one grid pixel away even when the scene is supersampled.
fn tangent_aa(pos: vec2<i32>, size: vec2<i32>, material: u32, invW: f32, color: vec3<f32>) -> vec3<f32> {
    let cells = output_kind() < OUTPUT_KITTY;
    let step = select(1, i32(round(frame.viewport.z)), cells);
    if any(pos < vec2(step)) || any(pos >= size - vec2(step)) { return color; }
    let west = pos - vec2(step, 0);
    let east = pos + vec2(step, 0);
    let north = pos - vec2(0, step);
    let south = pos + vec2(0, step);
    let ids = vec4(textureLoad(picking, west, 0).x, textureLoad(picking, east, 0).x,
                   textureLoad(picking, north, 0).x, textureLoad(picking, south, 0).x);
    if any((ids & vec4(255u)) != vec4(material)) { return color; }
    let depths = vec4(geometry_inv_w(textureLoad(geometry, west, 0)), geometry_inv_w(textureLoad(geometry, east, 0)),
                      geometry_inv_w(textureLoad(geometry, north, 0)), geometry_inv_w(textureLoad(geometry, south, 0)));
    if any(abs(depths - vec4(invW)) >= vec4(invW * 0.008)) { return color; }

    let w = straight_color(west);
    let e = straight_color(east);
    let n = straight_color(north);
    let s = straight_color(south);
    let weights = vec3(0.2126, 0.7152, 0.0722);
    let center = dot(color, weights);
    let luma = vec4(dot(w, weights), dot(e, weights), dot(n, weights), dot(s, weights));
    let lo = min(center, min(min(luma.x, luma.y), min(luma.z, luma.w)));
    let hi = max(center, max(max(luma.x, luma.y), max(luma.z, luma.w)));
    let contrast = hi - lo;
    if contrast <= max(0.035, hi * 0.10) { return color; }
    let subpixel = min(abs(dot(luma, vec4(0.25)) - center) / contrast, 0.75);
    let curvature = abs(luma.xz + luma.yw - vec2(2.0 * center));
    let tangent = 0.5 * select(n + s, w + e, curvature.y >= curvature.x);
    if cells {
        // Where both axes curve, a single tangent is unstable across adjacent glyphs.
        let corner = min(curvature.x, curvature.y) / max(max(curvature.x, curvature.y), 1e-5);
        let filtered = mix(tangent, 0.25 * (w + e + n + s), smoothstep(0.0, 0.5, corner));
        return mix(color, filtered, subpixel);
    }
    return mix(color, tangent, 0.28 * subpixel);
}

// Keep the face in focus. Only distant rear hair and accessories can join the Vogel disk.
fn portrait_dof(pos: vec2<i32>, size: vec2<i32>, centerDepth: f32, color: vec3<f32>) -> vec3<f32> {
    let projectedRadius = frame.head.w * frame.studio.w / max(frame.projection.x, 0.01);
    let closeFactor = smoothstep(0.64, 0.75, projectedRadius);
    if closeFactor <= 0.0 { return color; }
    let forward = vec3(-frame.camera.y * frame.camera.z, frame.camera.w, frame.camera.x * frame.camera.z);
    let eye = frame.focus.xyz - forward * frame.projection.x;
    let focusDepth = dot(frame.head.xyz - eye, forward);
    if focusDepth <= 0.0 { return color; }
    let farStart = focusDepth + frame.head.w * 0.85;
    let coc = clamp((centerDepth - farStart) / max(frame.head.w * 2.1, 0.01), 0.0, 1.0);
    let scale = frame.viewport.z;
    let radiusPx = coc * closeFactor * 2.8 * clamp(f32(size.y) / scale / 360.0, 0.65, 3.0) * scale;
    if radiusPx < 0.45 { return color; }

    var sum = color;
    var weight = 1.0;
    for (var i = 0u; i < 8u; i++) {
        let tap = clamp(pos + vec2<i32>(round(bokeh8[i] * radiusPx)), vec2(0), size - vec2(1));
        if depth_at(tap) <= focusDepth + frame.head.w * 0.60 { continue; }
        let sample = textureLoad(scene, tap, 0);
        if sample.a > 0.15 {
            let w = 1.0 - 0.25 * dot(bokeh8[i], bokeh8[i]);
            sum += (sample.rgb / sample.a) * w;
            weight += w;
        }
    }
    return sum / weight;
}

@fragment fn spatial_fragment(@builtin(position) position: vec4<f32>) -> @location(0) vec4<f32> {
    let pos = vec2<i32>(position.xy);
    let size = vec2<i32>(textureDimensions(scene));
    let colorSample = textureLoad(scene, pos, 0);
    let coverage = clamp(colorSample.a, 0.0, 1.0);
    if coverage <= 0.0 { return vec4(0.0); }
    let pick = textureLoad(picking, pos, 0).x;
    let material = pick & 255u;
    // MSAA outlines and sub-threshold transparent layers still contribute to bloom.
    if material == 0u { return colorSample; }

    let role = (pick >> 8u) & 15u;
    let geomSample = textureLoad(geometry, pos, 0);
    let invW = geometry_inv_w(geomSample);
    let centerDepth = linear_depth(invW);
    if centerDepth <= 0.0 { return colorSample; }
    var foreground = colorSample.rgb / max(coverage, 0.00001);
    let ssScale = frame.viewport.z;

    if frame.head.w > 0.0 && coverage > 0.95 {
        foreground = tangent_aa(pos, size, material, invW, foreground);
    }
    if (options.flags & FLAG_DOF) != 0u && frame.head.w > 0.0 {
        foreground = portrait_dof(pos, size, centerDepth, foreground);
    }

    let light = view_light_dir2d();
    let pixelStep = vec2(2.0, -2.0) / (vec2<f32>(size) * vec2(frame.projection.y, frame.studio.w));
    let ray = vec3((position.xy - 0.5 * vec2<f32>(size)) * pixelStep, -1.0);
    let n = geometry_normal(geomSample);
    foreground *= contact_ao(pos, size, centerDepth, ray, pixelStep, n, geometry_aux(geomSample));
    // 0 = spatial fallback, 1 = stencil fringe, 2 = authored compositing for all roles.
    if frame.head_up.w < 1.5 && (frame.head_up.w <= 0.5 || role == 2u) {
        let shadow = hair_drop_shadow(pos, size, role, centerDepth, light, ssScale);
        foreground *= mix(vec3(1.0), vec3(0.74, 0.56, 0.61), shadow);
    }
    foreground += directional_rim(pos, size, centerDepth, ray, n, geomSample, light);
    return vec4(foreground * coverage, coverage);
}
