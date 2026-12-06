# Avatar architecture

`Galatea.Avatar` (`src/Galatea.Client/Avatar/`) implements Galatea's unified stage director, zero-GPU 2D companion renderer, and optional 3D terminal character renderer inside `Galatea.Client`, with no dependency on `Galatea.Agent`. See [Terminal avatar](avatar.md) for user setup and controls, [Implementation status](status.md#terminal-rendering-and-avatar) for GPU and terminal qualification limits, and `src/Galatea.Client/Galatea.Client.fsproj` for the file list and compile order.

## Unified stage director

`AvatarDirectorBridge` turns immutable client snapshots into `DirectorInput` observations. Its tracker counts streaming text growth, tracks turn duration and tool calls, and observes completed compaction summaries. Channel observations prefer the streaming, running, or waiting member's Session binding. Switching active surfaces or observed Sessions resets the tracker and director, including thinking timers, completion beats, and the most recent live model activity timestamp.

`AvatarDirector.step` drives both views with six `PoseSlot` values (`Natural`, `Ponder`, `Duty`, `Proud`, `Fluster`, `Doze`), eight emotions (`Calm`, `Cheerful`, `Focused`, `Thoughtful`, `Curious`, `Flustered`, `Weary`, `Sleepy`), and four gazes (`Viewer`, `Composer`, `Workspace`, `Distant`). Ordinary pose and emotion changes dwell for 600 ms. Sleep, wake, and changes to the cache cue take effect at once.

Both views use the director's activity predicate to refresh the idle timestamp during in-app work and when it ends. They start awake and enter sleep at the five-minute deadline. The director gives 2D the doze pose. The PMX worker derives sleeping presence from the same deadline and samples the current blend to reverse a wake smoothly. A completion beat alone leaves the character asleep.

The cache cue appears for ages from four minutes up to five minutes after observed live model activity ends. Historical items and empty drafts leave the timestamp unset. A new send or ongoing model work clears the observed age. Drafts and panels preserve the cue and direct its gaze. Urgent intents, questions, live work, clicks, and completion beats take priority.

Thinking deepens after eight seconds and becomes provider waiting after twenty. Context pressure moves from fresh below 55%, through focus, to weariness at 85% and overload at 92%. Continuous `Fatigue` spans zero to one. Turns lasting at least three seconds or using at least two tools produce a 2.5-second proud completion beat. Clean compaction also produces this beat. Trivial replies settle quietly. Completion requires a new completed assistant item in the observed turn, without failure, interruption, or a pending question. History pagination cannot add tools to that turn. Compaction tracking ends on failure, interruption, disconnect, or an operation ending without a newer summary. Only a summary newer than the pre-compact tail can complete the tracked operation.

The companion cuts directly between poses. Calm expression changes dissolve within the face patch over 120 ms. Urgent expressions, blinks, and syllables cut immediately. Three blink phases close the eyelids briefly. Four lip steps advance only when streaming text grows and close after a 350 ms pause.

`toPmxDirective` supplies expression, gaze, fatigue, nods or waves, and speaking. The cache cue uses `Expression.Troubled` and raises fatigue to at least 0.65. `Animator` damps gaze and morph changes over approximately 200 ms. `AvatarView` preserves camera controls and face/body picking reactions while applying these directives.

## Companion pipeline

`StageController` owns the single `AvatarDirectorRunner` (shared director state, observation tracker, and animation clock) and publishes immutable `StagePerformance` snapshots to both `AvatarView` and `CompanionView`, while `ClientSnapshot` holds the discovered `CompanionPack` catalog. `Tui.CompanionView` owns one `CompanionRenderer` and renders backdrops as a read-only view. The runtime derives the catalog path from the preferences file's sibling `companions/` directory. A configured PMX model suppresses this view. Missing or disabled packs and viewports below 20 columns or 8 rows return no backdrop. Directory reloads keep the displayed frame and in-flight request when the active pack revision and directory are unchanged. Same-size switches retain the previous frame while its pack revision remains available in the catalog (with picking paused across pack or revision changes) until the replacement completes; removed or replaced revisions, cold renders, and supported-size resizes draw a solid stage backdrop to preserve scrims and stage colors. Invalid packs skipped during discovery report a deduplicated attention warning that clears once discovery recovers. File access and PNG decoding failures disable the affected pack revision at its current directory and report one client notice through `BeforeFrame`. A stage failure clears the image. Reload retains disabled pack identities that still appear in the catalog and forgets the rest.

`CompanionPack` validates strict version-one manifests, lowercase pack IDs (excluding reserved `auto` and `off`), relative paths, regular files, complete PNG decoding and dimensions, and license metadata. It rejects links and traversal. Asset SHA-256 content digests identify a pack revision. The optional release installer verifies a pinned SHA-256 archive digest before bounded extraction and validated publication. The loader validates each distinct PNG once and caps their aggregate decoded area at 128 Mi pixels. Installation publishes an immutable version directory through an atomic pointer and reuses it for the same verified archive digest. Catalog discovery observes cancellation between packs and asset decodes. Older reader snapshots keep their asset paths. Art and its license remain separate from MIT source code. [Terminal avatar](avatar.md#pack-format) owns the manifest example.

During pack validation, the loader measures pixels with alpha of at least 26 on the 0–255 scale in manifest canvas coordinates. The full silhouette of the natural pose supplies `NaturalBounds`, with the full canvas as a fallback for transparent art. The rotated face rectangle fixes the sides of `HeadBounds` with a margin of 10% of its rotated width on each side. The sides and bottom are clamped to the canvas. The top starts at the clamped rotated face top and can rise to the minimum opaque pixel top across all poses. A pixel contributes only if its half-open horizontal interval in manifest coordinates overlaps the protected span and its top is above the protected bottom.

`CompanionRenderer` uses the terminal's reported cell pixel dimensions (default 8×16) to frame the stage in physical pixels. It scales the body to fill the viewport, limiting zoom to 1.35 times the height fit and keeping the protected head visible. It centers between the face and body and normally anchors the portrait near the top, cropping the lower torso as needed. When the protected head limits the scale below the body height fit, it targets the natural torso's bottom at the viewport bottom. In both cases it clamps the vertical position to keep the protected head inside the viewport. The transform stays fixed across animation frames.

The renderer composites pose bases, feathered face patches, and optional emotes in a managed RGBA bitmap at the pack's canvas resolution. OneImage decodes PNG assets and converts embedded color profiles to premultiplied sRGB. `CompanionEncoder` inverse-maps the physical viewport into that bitmap and reads the premultiplied RGBA bytes directly. It filters in linear light with fractional box integration when reducing and bilinear interpolation when magnifying. Bounded workers reuse scratch space while writing disjoint row bands. Pixel mode processes narrow strips with guard samples around their edges.

- Chars composites 8×16 samples per cell over the backdrop. Flat cells use Space with the sampled color. For detailed cells, `GlyphFitter` compiles the 86 single-column masks that `GlyphCatalog` loads from the packaged `glyphs.bin`. The fitter uses a centered summed-area table and weighted Oklab least squares, then scores the sRGB8 colors. Gamut mapping limits chroma at the outer boundary for the fitted lightness and hue. Toward blue, channel clipping keeps the mapping continuous where a ray leaves the gamut and reenters before that boundary. A failed atlas load restores the native terminal palette and UI and reports one notice. The pack remains available to other modes. The first shortcut into Chars saves the choice before attempting the atlas load. Once an atlas failure is known, the hidden-stage display shortcut skips Chars.
- Pixel samples a 4×4 tap lattice per logical pixel. Half blocks carry the two logical pixel colors, quantized to RGB555 in Color. A 50% coverage cutoff sets the silhouette, which receives selective outlines that preserve retained catchlights. The sampler preserves small ink lines and highlights. Smooth interiors use ordered dithering anchored to the sprite canvas.
- Braille uses a 2×4 dot grid with sprite-anchored ordered halftoning. Both color settings preserve the same masks, coverage, polarity, and exact backdrop. Color uses the sampled sprite colors. Mono mixes the backdrop lightness toward the theme foreground and scales the foreground chroma by `0.38 + 0.36 × t`, where `t` is sprite lightness on dark backdrops and its inverse on light backdrops.

Chars and Pixel in Mono share a ramp sorted by Oklab lightness. When the theme colors are less than 0.35 apart in lightness, the ramp uses neutral ink at 0.88 for dark backdrops or 0.12 for light backdrops. The ramp insets both endpoints by 6% of their span and uses 35% of the chosen ink chroma with the fixed-lightness, fixed-hue gamut mapper. Sprite shadows stay at the dark end on both palettes. Chars maps each covered sample's straight sprite lightness before linear compositing and glyph fitting. Pixel maps to 16 ramp entries. It dithers smooth interiors using the sprite-anchored Bayer threshold and a lightness contrast gate, rounds ordinary edges to the nearest entry, rounds retained ink and outlines down, and rounds catchlights up. Uncovered halves retain the exact backdrop.

Chars uses any sampled coverage for picking. Braille requires at least 10% coverage in one subcell. Pixel requires at least one surviving half. Empty cells use ASCII Space with both colors set to the backdrop. UI layers apply frosted scrims to the final cells through `CellBuffer.DimRect`. The frame LRU reuses immutable cell frames and caps the cache at 64 frames and 32 MiB of packed cell data while always keeping the newest frame. Dirty-region reuse requires matching frame geometry. The decoded bitmap LRU has separate count and byte limits.

The UI publishes the desired stage and gallery together through a single-slot channel. The worker reconciles the newest message between renders and serves the stage first. The UI accepts results through versioned replies for its current requests. Request equality and the frame LRU share a visual key. It includes the validated asset identity and frame geometry, the resolved pose, face and emote inputs, and the quantized dissolve step when a previous face exists.

The view arms one resettable monotonic timer for the next transition, blink (`AvatarDirector.nextBlinkWakeup`), lip close, thinking milestone, completion, dwell, cache cue, or sleep deadline. During active speech, `CompanionView` coalesces rapid speaking lip-step updates within a 180 ms window while delivering speech onset, silence close, blinks when the mouth is closed, emotions, and poses immediately. Unavailable or suspended companions cancel wakeups. Frame preparation and shutdown observe timer callback failures. Disposal joins timer callbacks and the render worker before returning.

## Ownership and frame flow

`Tui.AvatarView` projects selected-conversation state and camera controls into immutable render inputs and owns one helper renderer process (`WorkerProcess`). The helper process owns PMX loading, animation evaluation, and native WebGPU (`wgpu-native`) resources. Both views consume the same cell display and color contracts and derive stage RGB from the palette published by the terminal client.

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
  - **Chars / Pixel / Braille**: Worker returns packed single-column characters, RGB colors, and per-cell picking IDs; TUI applies UI scrims via `CellBuffer.DimRect`.
  - **Kitty / Sixel**: The worker derives the pixel viewport from the terminal's `CSI 16 t` cell-pixel dimensions (default `8×16`), capped at 8,388,608 pixels and 8,192 pixels per side. Kitty further reduces the resolution before readback to fit the 8 MiB message budget after reserving hit-testing cells. The worker applies scrims before encoding Sub-filtered ZLib PNG for Kitty (`a=T,f=100,i=42,z=-1,q=2`, 2,048-byte chunks) or adaptive 64-color RLE Sixel. An encoding that exhausts the budget returns the fitted cells without a graphics payload. Sixel stops writing at the budget, and the graphics cache keeps only encodings that fit.
  - The worker reuses scrim lookup tables and retains the last encoded payload. Matching dimensions, format, and post-scrim RGB reuse that payload in a separate frame-owned buffer alongside fresh hit-test cells.
  - Kitty draws at `z=-1` behind text; Sixel emits its raster before redrawing overlaid UI cells (re-emitting when overlaid text is cleared). Graphics payloads are written outside `DEC 2026`, with Sixel using `?8452h`/`?8452l` at the bottom edge.
- **IPC**: The worker communicates over a user-private Unix socket (short path under `/private/tmp` on macOS) with at most one frame request in flight. Readback polls nonblocking driver state with 25–200 µs sleeps inside 2 ms slices (checking cancellation and the 10-second timeout between slices). The camera handshake identifies software adapters. The 114-byte render header carries the color setting and two 24-bit RGB values in three 32-bit words. Display codes are Chars 0, Braille 1, Kitty 2, Sixel 3, and Pixel 4. Each returned cell is 20 bytes.
- **Pacing**: Motion caps are 60 FPS for hardware cells, 24 FPS for software cells, 30 FPS for Kitty, and 24 FPS for Sixel. Calm idle caps at 15 FPS. The worker coordinator interrupts its wait for new input, gives the first motion from calm an immediate frame, and coalesces further input at the active cap.
- **Parking**: After 2.4 seconds of sleep ease-in, the coordinator renders a final settled pose and waits for input without submitting render requests. Viewport, camera, visual, or scrim changes can refresh the fixed pose once while asleep. A Kitty or Sixel resize uses the scrims from the resized layout. Diagnostics show the park once the current settled frame is accepted. The view retains hit-testing and measures inactivity and cache age with a live monotonic clock. Pose time resumes from the settled frame on wake, using active pacing through the 1.25-second transition.
- **Validation and failure**: Clients validate frame dimensions, single-column glyph widths, Base64 PNG headers (Kitty), and printable DCS bodies (Sixel). Pooled frame buffers recycle when replaced. Discrete scene or viewport mismatches drop stale results. Mode, color, and palette changes also clear the displayed frame. If the base viewport exceeds the GPU budget or adapter limits, the worker reports a temporary refusal without a cell buffer. The client clears the image and waits for a size or mode change before retrying. A renderer fault detaches the avatar with a notice.

## Renderer lifecycle

The child creates, uses, and disposes each GPU renderer on one dedicated thread. Parent shutdown can claim an in-progress launch and reap the child once process creation returns.

- **Adapter selection**: Auto tries compatible discrete, integrated, and CPU adapters in that order. Native backends take precedence over GL within each class. Device creation failure advances to the next ranked adapter. WSL uses DXCore to configure Mesa D3D12 only when it finds matching hardware. The native backend can still enumerate Vulkan software adapters.

An external managed host that loads Galatea dynamically can set `AppContext.SetData("Galatea.App.Path", absoluteAppDllPath)` before starting a worker. The App uses its own executable when published as a single file.

- **Timeouts**: 30 seconds for worker startup, 10 seconds per frame. Client cancellation interrupts pipe waits immediately.
- **Shutdown**: Closing the view stops frame scheduling immediately. The in-flight frame and graceful worker exit share one two-second deadline. When the frame finishes, the worker receives a stop message and disposes the GPU on its render thread. At the deadline, the client cancels outstanding pipe I/O, kills a surviving worker, and allows two more seconds to reap it.
- **Orphan protection**: A dedicated child pipe reader stays active across native init, rendering, and disposal; losing the client connection terminates the worker without waiting on GPU cleanup.
- **WSL2 note**: Cleanup keeps an already-loaded D3D12 core library resident until process exit so Mesa thread-exit destructors remain safe. Managed timeouts cannot recover from a hung kernel graphics driver.

Check GPU destruction and native thread-exit destructors on Linux (after building `avatar-native` and Debug App):

```sh
rid=$(dotnet msbuild src/Galatea.App -getProperty:NETCoreSdkRuntimeIdentifier)
cmake -S src/Galatea.App/Avatar/Native -B artifacts/avatar-native/wgpu-build/"$rid" -DWGPU_ROOT="$PWD/artifacts/avatar-native/wgpu-native/$rid" -DGALATEA_AVATAR_CHECKS=ON
cmake --build artifacts/avatar-native/wgpu-build/"$rid" --target check-lifetime check-glyphs check-studio
timeout 30s artifacts/avatar-native/wgpu-build/"$rid"/check-lifetime src/Galatea.App/Avatar/Assets/shaders artifacts/avatar-native/gpu/"$rid"/studio.bin
```

## Shading and material profiles

Studio shading is the single lighting pipeline. For humanoid PMX rigs (`頭`, torso hierarchy, and at least three materials), the renderer infers material roles (`face`, `eye`, `hair`, `skin`, `cloth`, `metal`, and occluded brow/lash `seeThrough`) from bone weights, facial Morphs, rigid bodies, head-space bounds, and texture chromaticity—never from material names. Non-humanoid assets fall back to `generic` cel shading.

- **PMX Toon handling**: Shared Toon slots always use the 10 built-in procedural ramps (reused per slot); local Toon textures resolve from the model directory. For materials with a PMX Toon texture, studio diffuse uses MMD's self-shadow terminator (`saturate(3 * N·L)`) and bottom-row shadow color (hue preserved, linear luminance capped at `0.55`). Cast shadows blend toward the same shadow color instead of darkening toward black.
- **Shadows and reflections**: Procedural 3-softbox HDR studio reflections load from build-time prefiltered `studio.bin`. Soft shadows use a single PCSS map with 16 Vogel-disk blocker samples and 16 PCF samples, at 2048² on hardware and 1024² on software, texel-snapped and tightened around `UpperBody` and `Close` framing.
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

Galatea.Client embeds the six WGSL sources, glyph atlas and third-party licenses under `avatar/shaders/` and `avatar/licenses/`. Build `avatar-native` before building the client to embed the generated `studio.bin`. Managed builds can run without it. GPU initialization requires it, and AOT builds fail during compilation if it is missing.

The client pins the eight named byte buffers during renderer creation. The C bridge validates the table before adapter selection, uploads the shaders and glyphs, and owns a writable copy of the studio data for the first reflection upload. The caller can release the entire table as soon as creation returns.

The native target writes both the bridge and wgpu-native as static archives and shared libraries under `artifacts/avatar-native/gpu/<rid>/`. JIT builds place the two shared libraries beside the executable. The bridge resolves its dependency through `$ORIGIN` on Linux and `@loader_path` on macOS.

### Budgets and PMX support

| resource | limit / contract |
|---|---|
| PMX file | Version `2.0` only, ≤ 128 MiB, 1–255 materials covering the index buffer in complete triangles, ≤ 1,000,000 Morph entries, finite vertices/weights, positive height |
| Skinning & Morphs | Supports BDEF1/2/4, SDEF (rigid transforms only), Group/Vertex/Bone/primary-UV Morphs, Material Morphs (diffuse/texture RGB and alpha), grants, and CCD IK. Skips `UV1`–`UV4`; unsupported skinning types and Flip/Impulse Morphs fail loading |
| Textures | Decoded via StbImageSharp; ≤ 128 MiB per file; ≤ 8192×8192 (model textures), ≤ 4096×4096 (`roughnessMap`, `normalMap`, `sdfMap`); shared 256 Mi-pixel base-level budget (duplicate paths reuse storage) |
| Viewport targets | 512 MiB GPU budget. Supersampling above `1×` must fit the 2,400,000 target-pixel quality cap and the adapter limits. If the `1×` grid exceeds the memory or adapter limits, the view parks until a size or mode change. |
| Shadows & studio assets | Enabled shadows add one `Depth32Float` and one `RGBA8Unorm` target (32 MiB on hardware, 8 MiB on software). `studio.bin` (magic `0x31545347`, generated at build time by `tools/Avatar/studio-assets.c`) uses < 0.5 MiB |
| Glyph atlas (`glyphs.bin`) | 86 curated 8×16 templates from Fairfax HD (header magic `0x414C5447`, stride `144`, ≤ 1 MiB, strictly ordered single-column codepoints starting at `U+0020`) |

Single-sided PMX materials cull backfaces (CW front faces) and use discard-free Early-Z shaders when opaque; texture alpha bounds skip unnecessary passes. Rebuild `avatar-native` and `Galatea.App` together after changing native/SDEF/readback interfaces.

### Build targets and hardware verification

`avatar-native` (Linux and macOS x64/ARM64) and `avatar-glyphs` run through `tools/Build` and are excluded from `check` (CI runs them separately):

```sh
dotnet run --project tools/Build -- --target avatar-glyphs
git diff --exit-code -- src/Galatea.App/Avatar/Assets/shaders/glyphs.bin
dotnet run --project tools/Build -- --target avatar-native
```

For the full Linux x64 executable, `publish-aot` links the static bridge and wgpu archives. The terminal starts the same executable with `--avatar-worker` and exchanges frames over its private pipe. `aot-smoke` exercises both the packaged Chars glyph atlas and a studio-lit PMX frame on llvmpipe with no adjacent asset directory. See [publishing](configuration.md#standalone-executable) and [platform qualification](status.md#standalone-executable).

To update the curated repertoire, edit `tools/Avatar/curated-font-samples.json`, run `avatar-glyphs`, and rebuild App.

After building `avatar-native` with `-DGALATEA_AVATAR_CHECKS=ON` and building Debug App, run the adapter and shader regressions:

```sh
rid=$(dotnet msbuild src/Galatea.App -getProperty:NETCoreSdkRuntimeIdentifier)
dotnet fsi -I:"$(dotnet msbuild src/Galatea.App -getProperty:TargetDir)" tests/Avatar/check-renderer.fsx
dotnet fsi -I:"$(dotnet msbuild src/Galatea.App -getProperty:TargetDir)" tests/Avatar/check-stability.fsx
artifacts/avatar-native/wgpu-build/"$rid"/check-glyphs src/Galatea.App/Avatar/Assets/shaders artifacts/avatar-native/gpu/"$rid"/studio.bin
artifacts/avatar-native/wgpu-build/"$rid"/check-lifetime src/Galatea.App/Avatar/Assets/shaders artifacts/avatar-native/gpu/"$rid"/studio.bin
artifacts/avatar-native/wgpu-build/"$rid"/check-studio artifacts/avatar-native/wgpu-build/"$rid"/studio.bin
```

`check-studio` requires no GPU; `check-renderer`, `check-stability`, `check-glyphs`, and `check-lifetime` exercise synthetic geometry, temporal stability, double-precision Oklab fitting, and native thread cleanup on the selected WebGPU adapter. Use `GALATEA_GPU=cpu` to repeat them with a software adapter.

## Diagnostic captures

Capture resolved pixels and fitted characters from one production GPU submission into an absent/empty output directory:

```sh
dotnet fsi -I:"$(dotnet msbuild src/Galatea.App -getProperty:TargetDir)" tools/Avatar/capture.fsx -- --model /absolute/model.pmx --output artifacts/avatar-quality/run-01
```

Optional flags: `--profile <json>`, `--gpu <selector>`, `--columns <n>` (default 80), `--rows <n>` (default 24), `--motion-frames <n>` (default 100 at 10 Hz; `0` disables motion), `--motion-profile authored|<vmd|json>`, `--motion-action idle|wave|nod|dance`, `--motion-view portrait|full`, `--glyphs full|pixel|braille`.

Outputs include source and reconstructed PNGs, packed cell JSON, ANSI frames, `frames.json` (scene inputs and RGB RMSE), `timing.json` (cell timing), `pixel-timing.json` (pixel-mode timing), and a manifest recording asset/shader/binary hashes (`motionProfileSha256` is `null` for `authored`). Timing covers managed render through GPU readback and excludes IPC and terminal presentation.

## Character fitting

- **Chars (`adaptive.wgsl`)**: Evaluates all 86 templates in one 128-lane GPU workgroup sweep in Oklab space (scaling lightness error by `1.25` to protect contours), adding gentle 4×4 Bayer dithering on smooth interiors and giving Space/half-blocks a slight tie-break bias on flat areas. Temporal selection keeps the previous cell whenever its direct error stays within 12% of the independent solve (clamped to RMS `0.006`–`0.012`), skipping search when within the minimum threshold. Software adapters omit the second solve that blends with history and retain the previous-cell error check.
- **Pixel**: Box-filters 16 two-by-two taps for each 8×8 half-cell. The coverage cutoff, ink and catchlight retention, selective outlines, RGB555 color, and 16-level mono ramp follow the Companion encoder. Neighbor coverage extends two half-pixels past the cell, so unchanged local pixels can still require a new fit.
- **Braille**: Divides each cell into 2×4 subcells with screen-continuous Bayer halftoning and ±0.045 per-dot temporal hysteresis. Dot polarity follows the backdrop's Oklab lightness. The backdrop is the exact stage RGB, and Mono uses the Companion paper-to-ink interpolation.
- **Palette and picking**: Resolve uses the stage backdrop and maps Chars and image foregrounds through the Companion Mono ramp before coverage compositing. Pixel and Braille apply their color mapping after feature and dot selection. All modes preserve material identity and world height for picking.
- **History resets**: Temporal history clears on framing, display, color, palette, or time discontinuities and on camera yaw or pitch jumps over 0.35 radians, zoom ratios over 1.25, and large pans. Continuous small drags keep history.
