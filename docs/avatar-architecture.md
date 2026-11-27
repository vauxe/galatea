# Avatar architecture

`Galatea.Avatar` (`src/Galatea.App/Avatar/`) implements Galatea's unified stage director, zero-GPU 2D companion renderer, and optional 3D terminal character renderer inside `Galatea.App`, with no dependency on `Galatea.Agent`. See [Terminal avatar](avatar.md) for user setup and controls, [Implementation status](status.md#terminal-rendering-and-avatar) for GPU and terminal qualification limits, and `src/Galatea.App/Galatea.App.fsproj` for the file list and compile order.

## Unified stage director

`AvatarDirectorBridge` turns immutable client snapshots into `DirectorInput` observations. Its immutable tracker counts streaming text growth, tracks turn duration and tool calls, and observes completed compaction summaries. It reads the actual `windowFocused` state updated by terminal focus events. Channel observations prefer the streaming, running, or waiting member's Session binding. It never changes agent state. Switching active surfaces or observed Sessions resets the tracker and director, including thinking timers and completion beats.

`AvatarDirector.step` drives both views with six `PoseSlot` values (`Natural`, `Ponder`, `Duty`, `Proud`, `Fluster`, `Doze`), eight emotions (`Calm`, `Cheerful`, `Focused`, `Thoughtful`, `Curious`, `Flustered`, `Weary`, `Sleepy`), and four gazes (`Viewer`, `Composer`, `Workspace`, `Distant`). Ordinary pose and emotion changes dwell for 600 ms. Questions, errors, focus changes, and clicks can bypass this hysteresis.

Thinking deepens after eight seconds and becomes provider waiting after twenty. Context pressure moves from fresh below 55%, through focus, to weariness at 85% and overload at 92%. Continuous `Fatigue` spans zero to one. Turns lasting at least three seconds or using at least two tools produce a 2.5-second proud completion beat. Clean compaction also produces this beat. Trivial replies settle quietly. Completion requires a new completed assistant item in the observed turn, without failure, interruption, or a pending question. History pagination cannot add tools to that turn. Compaction tracking ends on failure, interruption, disconnect, or an operation ending without a newer summary. Only a summary newer than the pre-compact tail can complete the tracked operation.

Three transition families keep the body stable: a roughly 120 ms inner-face dissolve, a snappy cut for urgent expressions and syllables, and a 110–180 ms kinetic pose swap. Proud poses bounce, flustered poses tremble, and sleep sinks gently. Pixel modes apply these offsets. Cell modes suppress them. Three blink phases close the eyelids briefly. Four lip steps advance only when streaming text grows and close after a 350 ms pause.

`toPmxDirective` maps thoughtful, flustered, and weary emotions to `Expression.Troubled`, never blush. It supplies gaze, continuous fatigue, nods or waves, speaking, and sleep presence. `Animator` damps gaze and morph changes over approximately 200 ms. `AvatarView` preserves camera controls and face/body picking reactions while applying these directives.

## Companion pipeline

`Tui.CompanionView` owns one `CompanionRenderer`, animation clock, director state, observation tracker, and explicitly discovered catalog. The runtime derives the catalog path from the preferences file's sibling `companions/` directory. A configured PMX model suppresses this view. Missing or disabled packs and viewports below 64 by 12 cells return no backdrop. File access and PNG decoding failures disable the affected pack revision, clear the image, and report one client notice through `BeforeFrame`. The same revision stays disabled after explicit reload. Other revisions remain eligible.

`CompanionPack` validates strict version-one manifests, relative paths, regular files, PNG dimensions, and license metadata. It rejects links and traversal. Asset SHA-256 content digests identify a pack revision. The optional release installer verifies a pinned SHA-256 archive digest before bounded extraction and validated publication. Art and its license remain separate from MIT source code. [Terminal avatar](avatar.md#pack-format) owns the manifest example.

`CompanionRenderer` composites pose bases, feathered face patches, and optional emotes with CPU SkiaSharp. It encodes Kitty PNG, Sixel, TrueColor Half-block, or Braille frames. A bounded 64-frame LRU cache reuses immutable encoded frames. A separate decoded-bitmap cache has count and byte bounds. Cache keys include asset revision, acting state, dimensions, mode, backdrop color, and graphics scrims. Picking uses character alpha captured before scrims, so transparent canvas and frosted UI do not create character hits. Half-block encoding uses ASCII spaces for fully transparent cells, with both colors set to the backdrop.

`FrameDrawn` supplies frosted graphics scrims. Cell modes use the terminal's cell scrims. Capabilities supply cell pixel dimensions and automatic Kitty/Sixel selection. The view schedules a cancellable `Task.Delay` for the next transition, blink, lip close, thinking milestone, completion, dwell, or sleep deadline. It has no continuous frame loop. Unfocused, paused, disabled, or yielded companions cancel wakeups. Disposal cancels wakeups and releases the renderer's bitmap and frame caches.

## Ownership and frame flow

`Tui.AvatarView` projects selected-conversation state and camera controls into immutable render inputs and owns one helper renderer process (`WorkerProcess`). The helper process owns PMX loading, animation evaluation, and native WebGPU (`wgpu-native`) resources.

```text
Client events -> selected conversation + camera state -> immutable render input
                                                               |
                                                       private pipe request
                                                               |
                                              worker process -> pose -> GPU passes
                                                               |
                                                      private pipe response
                                                               |
                                                      latest completed frame [1]
                                                               |
                                              UI selects compatible frame -> ANSI output
```

- **GPU pipeline**: Runs Vertex and primary UV Morphs, skinning, opaque rasterization, and two-pass ordered 4× MSAA premultiplied alpha blending (backfaces then frontfaces). Optional multi-level HDR bloom feeds a screen-space resolve pass (AgX tone mapping, contact AO, rim light, hair shadows, portrait DoF, and outlines), followed by linear-light downsampling and character fitting or pixel readback.
- **Output formats**:
  - **Chars / Braille**: Worker returns packed single-column characters, RGB colors, and per-cell picking IDs; TUI applies UI scrims via `CellBuffer.DimRect`.
  - **Kitty / Sixel**: Worker reads back resolved pixels at the terminal's `CSI 16 t` cell-pixel dimensions (default `8×16`, capped at 8,388,608 total pixels and 8,192 px per side) and applies UI scrim rectangles on the raster. It encodes either Sub-filtered ZLib PNG chunks for Kitty (`a=T,f=100,i=42,z=-1,q=2`, 2,048-byte chunks) or an adaptive 64-color RLE Sixel DCS stream, while hit-testing cells keep using the 8×16 sampling grid.
  - Kitty draws at `z=-1` behind text; Sixel emits its raster before redrawing overlaid UI cells (re-emitting when overlaid text is cleared). Graphics payloads are written outside `DEC 2026`, with Sixel using `?8452h`/`?8452l` at the bottom edge.
- **IPC and pacing**: The worker communicates over a user-private Unix socket (short path under `/private/tmp` on macOS) with at most one frame request in flight. Readback polls nonblocking driver state with 25–200 µs sleeps inside 2 ms slices (checking cancellation and the 10-second timeout between slices). Frame rates cap at 60 FPS for Chars/Braille, 30 FPS for Kitty, and 24 FPS for Sixel.
- **Validation and failure**: Clients validate frame dimensions, single-column glyph widths, Base64 PNG headers (Kitty), and printable DCS bodies (Sixel). Pooled frame buffers recycle when replaced; discrete scene or viewport mismatches drop stale frames. Any renderer error detaches the avatar with a client notice without automatic restarts or impact on the conversation.

## Renderer lifecycle

- **Timeouts**: 30 seconds for worker startup, 10 seconds per frame. Client cancellation interrupts pipe waits immediately.
- **Shutdown**: Cancels pending frames, closes the pipe, allows 2 seconds for graceful exit plus 2 seconds after forced process-tree termination, within a 5-second total cleanup wait.
- **Orphan protection**: A dedicated child pipe reader stays active across native init, rendering, and disposal; losing the client connection terminates the worker without waiting on GPU cleanup.
- **WSL2 note**: Cleanup keeps an already-loaded D3D12 core library resident until process exit so Mesa thread-exit destructors remain safe. Managed timeouts cannot recover from a hung kernel graphics driver.

Check GPU destruction and native thread-exit destructors on Linux (after building `avatar-native` and Debug App):

```sh
cmake -S src/Galatea.App/Avatar/Native -B artifacts/avatar-native/wgpu-build -DGALATEA_AVATAR_CHECKS=ON
cmake --build artifacts/avatar-native/wgpu-build --target check-lifetime
timeout 30s artifacts/avatar-native/wgpu-build/check-lifetime src/Galatea.App/bin/Debug/net10.0/avatar/shaders
```

## Shading and material profiles

Studio shading is the single lighting pipeline. For humanoid PMX rigs (`頭`, torso hierarchy, and at least three materials), the renderer infers material roles (`face`, `eye`, `hair`, `skin`, `cloth`, `metal`, and occluded brow/lash `seeThrough`) from bone weights, facial Morphs, rigid bodies, head-space bounds, and texture chromaticity—never from material names. Non-humanoid assets fall back to `generic` cel shading.

- **PMX Toon handling**: Shared Toon slots always use the 10 built-in procedural ramps (reused per slot); local Toon textures resolve from the model directory. For materials with a PMX Toon texture, studio diffuse uses MMD's self-shadow terminator (`saturate(3 * N·L)`) and bottom-row shadow color (hue preserved, linear luminance capped at `0.55`). Cast shadows blend toward the same shadow color instead of darkening toward black.
- **Shadows and reflections**: Procedural 3-softbox HDR studio reflections load from build-time prefiltered `studio.bin`. Soft shadows use a single 2048² PCSS map (16 Vogel-disk blocker samples and 16 PCF samples), texel-snapped and tightened around `UpperBody` and `Close` framing.
- **Post-processing and accents**: The resolve pass combines paired-sample contact AO, 8-tap `hairShadow` (from `hair` onto `face`, `skin`, and `eye`), screen-space silhouette rim light, `Close` portrait bokeh DoF, subpixel luma-contrast AA, 4× MSAA inverted-hull outlines (`EdgeScale`), and AgX tone mapping. Selective HDR bloom extracts the max-RGB channel with a soft quadratic knee from `0.44` around `threshold = 0.88` across up to 5 mip levels.

### Offline material profile JSON

The [offline capture tool](#diagnostic-captures) accepts strict JSON material profiles (≤ 1 MiB) bound by `modelSha256` and explicit zero-based material indices:

```json
{
  "model": "Example character",
  "modelSha256": "<64-hex SHA-256 of the PMX file>",
  "lighting": {
    "direction": [-0.35, 0.45, -0.82],
    "key": 1.1, "fill": 0.4, "rim": 0.08, "shadow": 0.65, "exposure": 1.0,
    "reflection": 0.9, "sourceRadius": 0.2,
    "ao": 0.35, "bloom": 0.25, "hairShadow": 0.55
  },
  "materials": [
    { "index": 0, "name": "Face", "role": "face", "roughness": 0.55, "normalSmooth": 0.65, "subsurface": 0.35 },
    { "index": 1, "name": "Hair", "role": "hair", "anisotropy": 0.6, "hairSpecular": 0.7 }
  ]
}
```

Role defaults:

| role | roughness | metalness | reflectance | wrap | authoredBlend | anisotropy | clearCoat | normalSmooth | selfShadow |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `generic` | 0.5 | 0 | 0.04 | 0 | 0.25 | 0 | 0 | 0 | 1 |
| `face` | 0.55 | 0 | 0.03 | 0.2 | 0.15 | 0 | 0 | 0.88 | 1 |
| `skin` | 0.55 | 0 | 0.03 | 0.2 | 0.15 | 0 | 0 | 0 | 1 |
| `eye` | 0.2 | 0 | 0.04 | 0 | 0.65 | 0 | 0.5 | 0 | 1 |
| `hair` | 0.4 | 0 | 0.04 | 0 | 0.1 | 0.6 | 0.2 | 0 | 1 |
| `cloth` | 0.72 | 0 | 0.035 | 0 | 0.1 | 0 | 0 | 0 | 1 |
| `metal` | 0.3 | 1 | 0.04 | 0 | 0 | 0 | 0 | 0 | 1 |

Key optional overrides (all values must be finite; unknown/duplicate fields fail loading):

- **Physical**: `roughness`/`clearCoatRoughness` (`0.08`–`1`, coat default `0.2`), `anisotropy` (`0`–`0.9`), `anisotropyRotation` (`±2π`), `metalness`/`reflectance`/`wrap`/`authoredBlend`/`clearCoat` (`0`–`1`).
- **Stylized**: `normalSmooth` (`0`–`1`; blends toward cranial normal, also active on head-region `skin`), `selfShadow` (`0`–`1`; `face`, `eye`, and head-region `skin` suppress depth-map acne when a head bone exists), `subsurface` + `subsurfaceColor`, `sheen` + `sheenColor`, `hairSpecular` (`0`–`2`) + `hairShift` (`-1`–`1`), `irisDepth` (`0`–`0.5`), and `outlineTint` (`0`–`1`). `seeThrough` (`false`/`true` or `0`–`1`, defaulting to `0.28` when `true`) renders occluded front-facing brows and lashes with depth-greater blending.
- **Toon band (`toon`)**: `shadeColor` (sRGB `[r,g,b]`), `shift` (`-1`–`1`, default `0`), `softness` (`0`–`1`, default `0.2`), `weight` (`0`–`1`, default `1`).
- **Pigment override**: `paintColor` (sRGB `[r,g,b]`) and `paintWeight` (`0`–`1`, default `1`) replace baked diffuse lighting while preserving texture alpha.
- **Auxiliary maps** (profile-relative paths, each ≤ 4096×4096 px, counted in the shared 256 Mi-pixel budget): `roughnessMap`, `normalMap` (with `normalStrength` `0`–`2`), and `sdfMap` (head-aligned facial shadow threshold; when omitted on `face` with a head bone, a real-time analytic 3D facial SDF runs instead).
- **Lighting bounds**: Nonzero `direction` (components ≤ 100,000), `key` (`0`–`8`), `fill` (`0`–`4`), `rim` (`0`–`2`), `shadow` (`0`–`1`), `exposure` (`(0, 8]`), `reflection` (`0`–`4`), `sourceRadius` (`0`–`0.35` rad), `ao` (`0`–`2`), `bloom` (`0`–`3`), `hairShadow` (`0`–`2`).

## Secondary motion

Before GPU init, the worker converts eligible PMX dynamic rigid bodies and 6DOF spring joints into up to 256 bone springs plus 256 sibling cross-joints. Kinematic and locked rigid bodies become up to 96 sphere or capsule colliders. Models without springs skip solver allocation.

- **Simulation**: Runs at 120 Hz (≤ 30 catch-up steps/frame), propagating topologically parent-to-child after primary pose, Group/Bone Morphs, rotation/translation grants, and bounded CCD IK (with Euler joint limits and analytical two-link knee continuity). Time reversal, reset, or gaps > 0.25 s reset spring state.
- **Collisions**: Alternates length/cone constraints with 6 capsule projection passes over the distal segment (`s ∈ [0.35, 1.0]` along each spring link from pivot to tip). Mesh collision and spring self-collision are not modeled.
- **Offline VMD clips**: Offline tools accept `authored` or a `.vmd` path (VMD v1/v2 ≤ 64 MiB, up to 500,000 Shift-JIS bone keyframes and 500,000 Morph keyframes separately, 30 FPS cubic Bezier playback). VMD bone tracks override procedural posing while free Morph tracks retain blinks and expressions.
- **Offline JSON profiles**: Accept a strict JSON spring profile (≤ 128 KiB, ≤ 64 springs, ≤ 32 capsules) bound by `modelSha256` and bone indices. Allowed ranges: stiffness `0`–`400`, damping `0`–`50`, gravity ≤ `20` heights/s², tip `0.0001`–`1` height, spring radius `0`–`0.2` height, capsule radius `(0, 0.5]` height, and `maxAngle` `(0, 1.2]` rad.

## Resources and builds

Source lives under `src/Galatea.App/Avatar/` (native C/WGSL in `Native/` and `Assets/shaders/`). Managed builds and tests require neither a GPU nor the native library; when built, native binaries, shaders, `studio.bin`, `glyphs.bin`, and third-party notices copy into `avatar/` beside `Galatea.App`.

### Budgets and PMX support

| resource | limit / contract |
|---|---|
| PMX file | Version `2.0` only, ≤ 128 MiB, 1–255 materials covering the index buffer in complete triangles, ≤ 1,000,000 Morph entries, finite vertices/weights, positive height |
| Skinning & Morphs | Supports BDEF1/2/4, SDEF (rigid transforms only), Group/Vertex/Bone/primary-UV/Material Morphs, grants, and CCD IK. Skips `UV1`–`UV4`; unsupported skinning types and Flip/Impulse Morphs fail loading |
| Textures | Decoded via StbImageSharp; ≤ 128 MiB per file; ≤ 8192×8192 (model textures), ≤ 4096×4096 (`roughnessMap`, `normalMap`, `sdfMap`); shared 256 Mi-pixel base-level budget (duplicate paths reuse storage) |
| Viewport targets | 512 MiB GPU budget; integer supersampling scale of the 8×16 cell grid (`2×` for Chars/Braille/capture, up to `3×` for high-DPI Kitty/Sixel), lowered automatically to stay ≤ 2,400,000 target pixels |
| Shadows & studio assets | Enabled shadows add one 2048² `Depth32Float` + one 2048² `RGBA8Unorm` target (32 MiB total); `studio.bin` (magic `0x31545347`, generated at build time by `tools/Avatar/studio-assets.c`) uses < 0.5 MiB |
| Glyph atlas (`glyphs.bin`) | 86 curated 8×16 templates from Fairfax HD (header magic `0x414C5447`, stride `144`, ≤ 1 MiB, strictly ordered single-column codepoints starting at `U+0020`) |

Single-sided PMX materials cull backfaces (CW front faces) and use discard-free Early-Z shaders when opaque; texture alpha bounds skip unnecessary passes. Rebuild `avatar-native` and `Galatea.App` together after changing native/SDEF/readback interfaces.

### Build targets and hardware verification

`avatar-native` (Linux and macOS x64/ARM64) and `avatar-glyphs` run through `tools/Build` and are excluded from `check` (CI runs them separately):

```sh
dotnet run --project tools/Build -- --target avatar-glyphs
git diff --exit-code -- src/Galatea.App/Avatar/Assets/shaders/glyphs.bin
dotnet run --project tools/Build -- --target avatar-native
```

To update the curated repertoire, edit `tools/Avatar/curated-font-samples.json`, run `avatar-glyphs`, and rebuild App.

After building `avatar-native` (with `-DGALATEA_AVATAR_CHECKS=ON`) and Debug App, run hardware/shader regressions:

```sh
dotnet fsi tests/Avatar/check-renderer.fsx
dotnet fsi tests/Avatar/check-stability.fsx
artifacts/avatar-native/wgpu-build/check-glyphs src/Galatea.App/Avatar/Assets/shaders
artifacts/avatar-native/wgpu-build/check-studio artifacts/avatar-native/wgpu-build/studio.bin
```

`check-studio` requires no GPU; `check-renderer`, `check-stability`, `check-glyphs`, and `check-lifetime` exercise synthetic geometry, temporal stability, double-precision Oklab fitting, and native thread cleanup on a GPU.

## Diagnostic captures

Capture resolved pixels and fitted characters from one production GPU submission into an absent/empty output directory:

```sh
dotnet fsi tools/Avatar/capture.fsx -- --model /absolute/model.pmx --output artifacts/avatar-quality/run-01
```

Optional flags: `--profile <json>`, `--gpu <selector>`, `--columns <n>` (default 80), `--rows <n>` (default 24), `--motion-frames <n>` (default 100 at 10 Hz; `0` disables motion), `--motion-profile authored|<vmd|json>`, `--motion-action idle|wave|nod|dance`, `--motion-view portrait|full`, `--glyphs full|braille`.

Outputs include source and reconstructed PNGs, packed cell JSON, ANSI frames, `frames.json` (scene inputs and RGB RMSE), `timing.json` (cell timing), `pixel-timing.json` (pixel-mode timing), and a manifest recording asset/shader/binary hashes (`motionProfileSha256` is `null` for `authored`). Timing covers managed render through GPU readback and excludes IPC and terminal presentation.

## Character fitting

- **Chars (`adaptive.wgsl`)**: Evaluates all 86 templates in one 128-lane GPU workgroup sweep in Oklab space (scaling lightness error by `1.25` to protect contours), adding gentle 4×4 Bayer dithering on smooth interiors and giving Space/half-blocks a slight tie-break bias on flat areas. Temporal selection keeps the previous cell whenever its direct error stays within 12% of the independent solve (clamped to RMS `0.006`–`0.012`), skipping search when within the minimum threshold.
- **Braille**: Divides each cell into 2×4 subcells (`4×4` px each) mapped through an Oklab lightness S-curve onto a screen-continuous 4×4 Bayer pattern, carving dark boundaries, lifting dark foreground chroma, tinting interior backgrounds `9`–`14%`, and applying `±0.045` per-dot temporal hysteresis.
- **History resets**: Temporal history clears on discrete scene resets, camera yaw/pitch jumps > 0.35 rad, zoom ratio > 1.25, large pans, framing or render-mode switches, or time reversal. Continuous small drags keep history.
