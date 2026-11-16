# Avatar rendering and display

The optional avatar appears above the real conversation and composer.
It uses the same client connection, Session selection, and message submission as the ordinary terminal client.
It generates no replies and sends no model requests.
The terminal is its only product display; pixel captures are offline diagnostics.

## Enable the avatar

1. Build the native renderer from the repository root:

```sh
dotnet run --project tools/Build -- --target avatar-native
```

The build uses the repository's .NET SDK, CMake, and C11 tools.
Linux also requires a C++17 compiler for WSL adapter discovery.
The build verifies the pinned Linux x64 archive hash before extraction.
For another host, set `GALATEA_WGPU_SHA256` to a reviewed official archive hash.
Downloads, extracted dependencies, and binaries stay under `artifacts/avatar-native/`.
This directory is ignored by Git; the build recreates it from the declared dependencies.
The build installs no system components.

2. Build App after building the native renderer:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build src/Galatea.App/Galatea.App.fsproj -c Release --no-restore
```

3. Add an `avatar` object to the selected application directory's `tui.json`:

```json
{
  "avatar": {
    "model": "/absolute/path/character/model.pmx",
    "toons": "/absolute/path/MMD/Data",
    "gpu": "auto",
    "render_fps": 60,
    "output_fps": 60
  }
}
```

Preserve existing preferences when editing this file.
Use absolute paths appropriate for the host operating system.
Models and their textures are user-supplied; retain their original usage terms.

4. Start the ordinary application or attached terminal client:

```sh
dotnet run --project src/Galatea.App -c Release --no-build
# Or connect to an existing shared host:
dotnet run --project src/Galatea.App -c Release --no-build -- open
```

Avatar options load at client startup.
Restart the client after editing them.
An absent or null `avatar` disables the feature and loads no GPU library.
Interface preference saves preserve the avatar options.

| Field | Behavior |
|---|---|
| `model` | Required absolute PMX 2.0 path |
| `toons` | Optional shared Toon texture directory; required when the model references shared Toon textures |
| `materials` | Optional absolute [studio profile](#material-profiles) path |
| `motion` | Optional absolute [secondary-motion profile](#secondary-motion) path |
| `gpu` | Optional adapter selector: `auto`, `discrete`, or an adapter-name substring |
| `lighting` | `studio` by default; `authored` uses the model's authored lighting without a studio profile |
| `render_fps` | Render ceiling; defaults to 60 FPS; zero means uncapped |
| `output_fps` | UI output ceiling; defaults to 60 FPS; zero means uncapped |

With studio lighting and no `materials` field, the renderer uses generic lighting and the model's own material properties.
The default key light favors the front of the model.
Diffuse fill and restrained shadows keep facial features readable in small character grids.
Model-specific material profiles are user-supplied.
The `materials` field requires `lighting` to be `studio`.
The removed `poses` and experimental `display` fields are rejected; delete them from existing avatar preferences.

Rates must be finite and either zero or at least one FPS.
Existing explicit rate values remain unchanged.
These ceilings do not specify physical screen refresh.

Unknown or duplicate avatar fields fail preference loading.
Missing assets or GPU initialization failures disable the avatar and report a client notice.
The conversation remains available.
The renderer starts in a separate process when the first visible frame is requested.
Model loading and GPU initialization do not block conversation input.
The avatar reports loading until its first frame arrives.

## Material profiles

Profiles cannot exceed one MiB.
A profile without `version` uses the legacy material-name object format.
Legacy numeric material values retain their existing meaning.
Version 2 binds the configuration to exact PMX bytes and explicit material indices:

```json
{
  "version": 2,
  "model": "Example character",
  "modelSha256": "<64 hexadecimal SHA-256 digits of the PMX file>",
  "lighting": {
    "direction": [-0.35, 0.45, -0.82],
    "key": 1.1, "fill": 0.4, "rim": 0.08, "shadow": 0.65, "exposure": 1.0,
    "reflection": 0.9, "sourceRadius": 0.2, "shadowSamples": 16
  },
  "materials": [
    { "index": 0, "name": "Face", "role": "face", "roughness": 0.55 },
    { "index": 1, "name": "Hair", "role": "hair", "anisotropy": 0.6 }
  ]
}
```

Replace the example digest, model name, and material array with values from the selected asset.
Every material requires one unique zero-based index, its exact name, and a role.
Repeated names are valid because indices identify materials.
The digest binds PMX bytes; it does not bind external textures.
Diagnostic manifests record texture hashes separately.
Version 2 rejects unknown fields, duplicate fields, unsupported versions, missing entries, and mismatched asset metadata.

Roles supply artistic starting values; they do not infer material names or generate control textures.
Face and skin share defaults; every other role has separate defaults:

| Role | Roughness | Metalness | Reflectance | Wrap | Authored blend | Anisotropy | Clear coat |
|---|---|---|---|---|---|---|---|
| `generic` | 0.5 | 0 | 0.04 | 0 | 0.25 | 0 | 0 |
| `face`, `skin` | 0.55 | 0 | 0.03 | 0.2 | 0.15 | 0 | 0 |
| `eye` | 0.2 | 0 | 0.04 | 0 | 0.65 | 0 | 0.5 |
| `hair` | 0.4 | 0 | 0.04 | 0 | 0.1 | 0.6 | 0.2 |
| `cloth` | 0.72 | 0 | 0.035 | 0 | 0.1 | 0 | 0 |
| `metal` | 0.3 | 1 | 0.04 | 0 | 0 | 0 | 0 |

Optional overrides are `roughness`, `metalness`, `reflectance`, `wrap`, `authoredBlend`, `anisotropy`, `anisotropyRotation`, `clearCoat`, and `clearCoatRoughness`.
Roughness and coat roughness accept 0.08 through 1; anisotropy accepts 0 through 0.9.
Rotation accepts radians within ±6.283186; other values accept 0 through 1.
All values must be finite.
Rotation defaults to zero; coat roughness defaults to 0.2.
`authoredBlend` mixes the authored Toon/Sphere appearance into physical studio shading.
Wrapped diffuse is an artistic approximation, not subsurface scattering.

Version 2 materials optionally accept a `toon` object for animation-style diffuse shading:

```json
"toon": {
  "shadeColor": [0.82, 0.65, 0.68],
  "shift": 0.1,
  "softness": 0.25,
  "weight": 0.7
}
```

Add this object to explicitly selected face or skin entries; roles do not enable it automatically.
`shadeColor` requires three finite sRGB components between zero and one.
The renderer decodes this tint into linear space and multiplies it by the material's diffuse color.
`shift` moves the light-facing threshold and accepts minus one through one; its default is zero.
Positive shifts enlarge the lit region.
`softness` sets the transition half-width in normal-light dot-product units, from zero through one; its default is 0.2.
Screen derivatives provide minimum filtering, including when softness is zero.
`weight` blends wrapped diffuse with the tinted band, from zero through one; its default is one.
An absent object or zero weight retains the existing diffuse response.
Legacy profiles reject this object.

The band modifies direct diffuse shape shading before cast-shadow attenuation.
Fill, rim, specular, clear coat, reflections, and the final authored blend retain their existing calculations.
This artistic response can illuminate back-facing normals; it does not simulate physical light transmission.
It uses deformed surface normals, not an authored face shadow mask or SDF.

An optional `paintColor` supplies three sRGB components between zero and one.
`paintWeight` blends decoded pigment into unpremultiplied texture RGB in linear space, before material tint and lighting.
It defaults to one when `paintColor` exists; otherwise, paint remains disabled.
`paintWeight` requires `paintColor` and accepts finite values from zero through one.
Texture alpha still controls transparency, picking, and shadows.
Use this override to replace baked lighting on uniformly painted surfaces; retain texture color where it carries intentional detail.

An optional `roughnessMap` supplies the red channel as linear data through the model's primary UV coordinates.
Paths resolve relative to the profile; the image uses clamp-to-edge addressing and linear filtering.
The map replaces scalar roughness and follows the shared texture budget and dimension limits.
UV derivatives supply anisotropic tangent directions; degenerate UVs select isotropic shading.

Lighting requires a nonzero three-component direction and finite bounded values.
Key accepts 0 through 8; fill accepts 0 through 4; rim accepts 0 through 2.
Shadow accepts 0 through 1; exposure accepts greater than zero through 8.
Direction components cannot exceed 100000 in magnitude.
Version 2 optionally accepts `reflection` from zero through four and `sourceRadius` from zero through 0.35 radians.
Both default to zero; legacy profiles keep both disabled.
Reflection controls a procedural HDR studio environment with three softboxes, aligned with the key light.
The renderer generates a GGX-prefiltered environment and split-sum BRDF table once when a renderer enables reflections.
Base surfaces and clear coat use separate roughness levels.
Environment reflections use isotropic filtering; direct highlights retain the material's anisotropy.
This distant environment does not include local reflections or scene occlusion.

The shadow filter uses geometric receiver normals and receiver-plane depth correction.
Zero source radius selects nine deterministic tent-filter taps.
A positive angular radius selects 25 blocker samples and 25 comparison samples for distance-dependent soft shadows.
Blocker depth correction uses the center of the sampled integer texel.
The filter caps its radius at 32 shadow texels; it does not simulate a finite rectangular emitter.
Version 2 also accepts `shadowSamples`: zero, eight, or sixteen; the default is zero.
Zero retains the single-map filter described above.
With positive source radius, eight or sixteen selects separate depth maps for deterministic emitter directions.
Each direction projects the actual receiver and applies local depth correction at the selected texel center.
The renderer averages visibility across these directions instead of estimating blocker distance.
Zero source radius retains the single-map filter regardless of the sample setting.
The finite sample count can produce discrete penumbra steps during motion.
These modes approximate a distant circular emitter, not a finite studio softbox.
Sampling remains fixed in light space to avoid randomized frame noise.

Before authoring a profile, inspect material indices, normals, UV orientation, alpha boundaries, and representative animated poses.
Use derived asset copies for repairs and retain their source terms.
Judge eye paint, hair reflections, skin, and clothing under the same lighting.
Save front, side, and moving comparisons before accepting an override.

## Secondary motion

An optional motion profile enables explicit bone springs for hair, clothing, or accessories.
The profile works with either lighting mode and loads before GPU initialization.
Without it, unbound bones retain their authored rest rotations.
Profiles cannot exceed 128 KiB and bind exact PMX bytes and bone indices.
Unknown fields, duplicate fields, mismatched bone names, and unsupported versions fail loading.

```json
{
  "version": 1,
  "modelSha256": "<64 hexadecimal SHA-256 digits of the PMX file>",
  "springs": [
    { "bone": 2, "name": "Hair", "tip": [0, -1, 0],
      "stiffness": 110, "damping": 12, "gravity": [0, -2, 0],
      "radius": 0.12, "maxAngle": 0.35 }
  ],
  "colliders": [
    { "bone": 1, "name": "Head", "start": [0, 0, 0],
      "end": [0, 1, 0], "radius": 0.5 }
  ]
}
```

Replace indices, names, dimensions, and the digest with values from the selected model.
Vectors use model units and the bone's untranslated bind axes; `tip`, `start`, and `end` are offsets from its pivot.
An equal capsule start and end defines a sphere.
Primary pose evaluation runs first; spring rotations then propagate through the bone hierarchy.
The same resulting pose drives color, shadows, picking, and SDEF.

Profiles permit 64 springs and 32 capsules.
Spring bones must be unique and cannot inherit another bone's rotation.
Capsules cannot attach below a simulated bone.
Stiffness accepts zero through 400 per second squared; damping accepts zero through 50 per second.
Gravity is acceleration in model units per second squared, with magnitude limited to 20 model heights.
Tip lengths range from 0.0001 model heights through one model height.
Spring radii range from zero through 0.2 model heights; capsule radii must exceed zero and cannot exceed 0.5 model heights.
Capsule offsets cannot exceed one model height; angular limits accept greater than zero through 1.2 radians.
All values must be finite.

Simulation uses 120 fixed steps per second and at most 30 steps per evaluation.
Repeated timestamps do not advance simulation.
Time reversal, an explicit renderer reset, or an input gap exceeding 0.25 seconds resets spring positions and velocity.
Camera changes retain simulation history.
Each step evaluates the requested action and gaze at its simulation time.
Changing those inputs between frames applies the latest controls during catch-up.

Length and cone constraints alternate with six capsule projection passes.
Collisions constrain spring tips; segment interiors, mesh surfaces, self-collision, and incompatible constraints have no penetration guarantee.
Keep capsules feasible within each spring's permitted cone and inspect animated intersections.
This bounded bone approximation does not import PMX rigid bodies or implement full MMD physics.

Speech controls the standard vowel Morphs while active; emotional vowels resume afterward.
Blinks suppress competing surprise and calm eyelid Morphs during closure.
Other expression and standard bone bindings retain their existing behavior.

## Interaction

The conversation reserves space for normal input padding, status, required controls, and at least four reading rows.
The composer grows with explicit newlines or wrapped text, up to six visible input rows.
Stage placement adapts to viewport geometry through `AvatarLayout`:
- `LeftStage`: on wide viewports (`>= 110` columns and `>= 18` rows), the stage docks on the left (`28`–`38` columns) without a vertical divider rule, blending its `#070B10` stage canvas and subtle bottom plinth glow directly into the conversation background so the conversation and composer retain full vertical height. On ultra-wide viewports (`>= 132` columns), opening a right Inspector drawer retains a compact portrait `LeftStage` (`24`–`28` columns) and biases gaze rightward (`+0.30` X) toward the inspected content.
- `TopCameo`: on medium viewports (`60`–`109` columns) with at least `12` rows remaining above the minimum conversation area, the stage docks above the conversation, capped at `14` rows, and yields height as the multiline composer grows.
- `Hidden`: insufficient width or height, or split drawers below `132` columns, hide the avatar and pause its animation clock before crowding the conversation area.

When no GPU avatar stage is active, empty zero-state conversations and active spine tips render a deterministic pure-CPU `2×4` Braille oscilloscope and formant waveform (`OscilloscopeView`) driven by the same six choreography states (`Idle`, `Thinking`, `Tool`, `Streaming`, `Question`, `Failed`).

Session-state choreography drives subtle gaze, expression, and nodding cues from the selected Session snapshot (`Idle`, `Thinking`, `Tool`, `Streaming`, `Question`, `Failed`), while `F1`–`F5` provide manual framing, expression, and action overrides.

Left drag orbits the camera; right drag pans it; the wheel changes zoom.
Clicking the head triggers a happy nod; clicking the body triggers a wave.
These clicks update the character's gaze without sending messages. Background clicks trigger no greeting.
Double-click resets the camera.

| Input | Action |
|---|---|
| F1 | Switch between upper-body and close framing |
| F2 | Fit the full figure |
| F3 | Wave |
| F4 | Cycle expressions |
| F5 | Toggle dance |
| F6 | Toggle warm tint and background palette |
| F7 | Pause or resume |
| F8 | Restore the default camera |
| F9 | Toggle help and renderer diagnostic overlay |

These shortcuts operate while the terminal avatar is visible.
Client key bindings and focused editor bindings take precedence.
Click the avatar to focus its canvas.
With canvas focus, Tab switches framing, Ctrl+arrows orbit or zoom, and Alt+arrows pan.
Enter or Esc returns focus to the composer without sending its draft.

By default the stage renders clean artwork without HUD text (`PAUSED · F7` or loading labels appear only when paused or awaiting frames). Pressing `F9` toggles the diagnostic overlay showing framing, action, expression, render rate, and render duration.
The rate counts GPU frames; it does not measure physical screen refresh.
Render duration includes communication with the renderer process; the first frame also includes initialization.
Set `GALATEA_FRAME_METRICS` to an output file before launch to record frame timing on exit.
The recorder retains the last 4096 observations of newly selected avatar frames that produce terminal output.
Its timestamps end at write completion, not physical presentation.
It reports median, P95, P99, and maximum durations, including intervals between completed writes.
`writtenFramesPerSecond` counts distinct avatar writes across the entire observation interval, including pauses and hidden periods.
Input timing starts when a render-input snapshot is published, rather than at the physical input event.

Mouth animation follows provisional assistant text in the selected conversation.
Reasoning and tool output do not trigger it.
This visual activity indicator generates no audio and does not perform speech lip synchronization.
Switching Sessions updates the indicator without changing backend work.

## Ownership and frame flow

`Avatar` is a module group inside `Galatea.App`; it has no Runtime dependency.
`Tui.AvatarView` adapts client state to scene inputs and owns a dedicated renderer process.
The existing terminal host owns input, focus, layout, and ANSI output.
The renderer process loads assets and owns all native GPU resources.

These arrows show runtime data:

```text
Client events -> selected conversation + camera state
                                |
                        immutable render input
                                |
                      private pipe request
                                |
                  renderer process -> pose -> GPU passes
                                |
                     private pipe cell response
                                |
                      latest completed frame [1]
                                |
                    UI selects compatible result
                                |
                   character image + hit information
                                |
                  conversation layout -> ANSI writer
```

The client captures animation time from a monotonic clock.
The renderer evaluates the captured scene and uploads reusable pose buffers.
GPU passes perform Morph and skinning, lighting, transparency composition, and character fitting.
Ordinary terminal rendering returns only packed characters, colors, and picking data to the CPU.
The child sends these packed cells to the client through a private pipe restricted to the same user.
Only one frame request can be outstanding; there is no frame request backlog.
The client validates message lengths and cell values before presentation.

Inside the renderer process, the bridge reads character frames asynchronously.
Pending readback uses nonblocking driver polls with short native sleeps.
Sleep requests increase from 50 to 400 microseconds within each one-millisecond slice.
Between slices, managed code checks cancellation and the ten-second timeout.
Operating-system scheduling can extend a sleep beyond its requested duration.
When updating this readback interface, rebuild the native renderer and App together.

Replacing an unconsumed completed frame returns its pooled buffer.
The UI copies selected results into immutable images before releasing pooled ownership.
Discrete scene changes and viewport dimensions must match before selection.

The [shared rendering contract](../src/Galatea.App/Tui/README.md#rendering) owns terminal queues, successful-frame commits, and run lifecycle.
A render failure stops avatar production and displays a notice without stopping the conversation.
The client does not restart a failed renderer automatically.

## Renderer lifecycle

Initialization allows 30 seconds after process launch; each frame response allows ten seconds.
Client cancellation interrupts pipe waiting, including initialization.
Timeouts, invalid responses, or child exit disable the avatar and initiate child cleanup.

Shutdown cancels pending frame work before requesting renderer disposal.
Graceful child exit allows two seconds; forced termination allows another two seconds of exit waiting.
The client limits its cleanup-task wait to five seconds and reports unsuccessful cleanup as a failure.
Linux uses a stable pidfd; Windows retains the process handle before authorizing initialization.
Linux requires x64 or arm64 with pidfd support.

On WSL, renderer cleanup retains an already-loaded D3D12 core library until process exit.
Its thread-exit callbacks must remain callable after Mesa releases the graphics context.
GPU objects are released normally; this changes no system files or environment settings.

An independent child pipe reader remains active during native initialization, rendering, and disposal.
Loss of the client connection terminates the child without waiting for GPU cleanup.
Other hosts rely on this pipe-loss behavior instead of signaling a potentially reused process identifier.
These deadlines bound managed waiting, not operating system I/O or recovery from a system-wide driver failure.
The [process boundary](sandbox.md#avatar-renderer) defines the helper's authority.

After building the native renderer and Debug App, Linux contributors can check GPU destruction and native thread exit:

```sh
cmake -S src/Galatea.App/Avatar/Native -B artifacts/avatar-native/wgpu-build -DGALATEA_AVATAR_CHECKS=ON
cmake --build artifacts/avatar-native/wgpu-build --target check-lifetime
timeout 30s artifacts/avatar-native/wgpu-build/check-lifetime src/Galatea.App/bin/Debug/net10.0/avatar/shaders
```

The check creates and destroys renderers on two successive native threads.
Each join waits for thread-local destructors; renderer disposal alone cannot establish successful thread exit.

## Resources and builds

Source lives under `src/Galatea.App/Avatar`; native code lives in its `Native` directory.
Shaders, the replaceable glyph table, and notices ship under `avatar/` beside App.
Native binaries are copied there when available during build or publish.
Build distributions on the target operating system and architecture.
Ordinary managed builds and tests do not require a GPU or a native build.

Texture decoding uses StbImageSharp and produces RGBA pixels during asset loading.
The loader checks dimensions before decoding and limits individual files to 128 MiB.
Model textures allow at most 8192 by 8192 pixels; roughness maps allow 4096 by 4096.

All model textures, shared Toon textures, retained color-map copies, and roughness maps share a 64 Mi-pixel budget.
The loader reserves pixels before decoding or creating retained copies.
Opaque textures shared by albedo and color maps reuse their storage.
This budget counts base-level pixels; it does not measure total process memory or driver allocations.

PMX files cannot exceed 128 MiB or contain more than one million Morph entries across all categories.
Models require 1 to 255 materials because the picking buffer reserves one byte for material identity.
Each material range must contain complete triangles; all ranges must cover the index buffer exactly.
The loader checks these contracts before loading textures.

PMX BDEF vertices use linear blending; SDEF vertices preserve their authored center and radius controls.
SDEF uses shortest-path quaternion interpolation for vertex positions and normals.
Vertex Morphs apply before deformation.
CPU camera bounds and GPU color, picking, and shadow passes use the same deformation contract.
CPU bounds cache each required bone rotation once per pose and skip normal deformation.
SDEF requires rigid bone transforms; scale, reflection, non-finite controls, and invalid weights fail explicitly.
The native skinning interface uses a versioned entry point to reject incompatible older binaries.
Rebuild the native renderer and App together after changing this interface.

PMX uses clockwise front faces.
Single-sided materials reject backfaces in color, picking, and shadow passes.
Double-sided materials retain both faces and reverse backface shading normals.
The renderer records alpha bounds across every uploaded texture mip level.
It skips material draws whose alpha bounds cannot reach the pass's accepted range.
Borderline bounds retain the draw to accommodate sampler precision differences.

Viewport targets and their compute buffers have a combined 512 MiB allocation budget.
The native renderer checks this budget before allocating resized targets.
Model assets, fixed lighting textures, and driver overhead are separate.

Shadow targets and pipelines follow the selected lighting mode.
Disabled shadows use only one-pixel binding placeholders and allocate no shadow pipeline.
Enabled shadows use 2048-square depth layers.
Single-map modes use 16 MiB of depth storage, or 32 MiB on GL for its depth-array compatibility requirement.
Only single-map soft shadows allocate and write an additional 16 MiB packed depth target for blocker searches.
Default filtered shadows and multi-direction shadows do not write packed depth.

Eight-direction shadows use 128 MiB; sixteen-direction shadows use 256 MiB, excluding binding placeholders and driver overhead.
These fixed targets are separate from the viewport allocation budget.
Mode changes allocate replacements before releasing previous targets; switching between eight and sixteen directions can briefly require 384 MiB.
Only the selected shadow pipeline remains allocated.

The native build generates `studio.bin` from `tools/Avatar/studio-assets.c`.
App packages this asset beside its shaders.
The renderer loads prefiltered reflections and the BRDF table; it performs no runtime integration.
The loader rejects missing, malformed, or non-finite data and disables the avatar through the existing failure path.
Enabled environment textures and their BRDF table use less than 0.5 MiB, excluding driver overhead.
Exceeding an asset or frame budget disables the avatar with a client notice.

The PMX importer supports BDEF1, BDEF2, BDEF4, and SDEF.
Unsupported skinning types fail loading.
Procedural animation uses bones and vertex Morphs; other Morph categories are skipped.
Animation binds common Japanese MMD bone and expression names; missing bindings skip the corresponding motion.
Secondary motion requires explicit indexed bone bindings; it does not classify fingers or hair by name.
Portrait framing targets the rest-position head bone, or estimates a target from mesh bounds when that bone is absent.
Material names do not classify body parts or change outlines, lighting, or framing.

The `avatar-glyphs` build target reproduces the default 8×16 coverage atlas from `tools/Avatar/curated-font-samples.json`:

```sh
dotnet run --project tools/Build -- --target avatar-glyphs
```

The default contains 802 manually selected Fairfax HD characters and an empty U+0020 baseline.
The source snapshot preserves all selected coverage values, font attribution, and the font hash.
The renderer samples eight columns and sixteen rows per cell, with a physical cell ratio of 1:2.
The matching grid therefore uses square samples.
Reproduction requires no installed font, image corpus, Python, or C compiler.
Fairfax HD notices ship in `avatar/licenses/Fairfax-HD-OFL.txt`.
The reference font does not establish agreement with terminal font fallback or built-in glyph drawing.

The committed source is the sole repertoire definition; generation does not discover or add characters.
Its selected characters were manually checked in the user's terminal configuration.
Scalar and width validation cannot detect missing glyphs in another terminal or font configuration.

The native renderer uses pinned wgpu-native and retained DirectX declaration headers.
Their notices are shipped with the avatar assets.

The avatar build targets run inside the existing F# build tool.
The `avatar-native` target uses a committed or explicitly supplied archive hash.
CI reproduces the atlas, then builds the Linux x64 bridge separately from managed checks.
These targets are not included in `check`.
For glyph-source or generator changes, run `avatar-glyphs` and review the generated `glyphs.bin` diff.
When no asset change is intended, verify a clean diff after running `avatar-glyphs`:

```sh
git diff --exit-code -- src/Galatea.App/Avatar/Assets/shaders/glyphs.bin
```

For native code or build changes, run `avatar-native`.
`Galatea.Build.Tests` references the Build project to verify source admission and atlas reproduction.
`Galatea.App.Tests` verifies the runtime format and frame admission.
Optional hardware regression checks live under `tests/Avatar`.
For rendering or shader changes, build the bridge and Debug App.
Then run the renderer checks on a compatible GPU:

```sh
dotnet fsi tests/Avatar/check-renderer.fsx
```

These checks use synthetic geometry to verify sidedness, transparency, lighting, picking, shadows, and frame-budget rejection.
They also verify selective Toon shading, zero-weight compatibility, deterministic hard bands, and retained cast shadows.
They also isolate environment reflection energy, roughness response, reproducible soft shadows, and zero-radius compatibility across emitter sample settings.
An unobstructed curved receiver checks false self-shadowing in each sampling mode, separately from the reference character's layered contact regions.
With `GALATEA_AVATAR_CHECKS=ON`, CMake builds `check-studio` for deterministic HDR prefilter and BRDF integration checks.
Run that executable after changing environment generation; it requires no GPU.
The character stability check compares animated substitutions with independent fitting while enforcing the current-frame error bound:

```sh
dotnet fsi tests/Avatar/check-stability.fsx
```

For ownership or shutdown changes, also run the [renderer lifetime check](#renderer-lifecycle).
[Implementation status](status.md#terminal-rendering-and-performance) records platform qualification and remaining limits.

## Diagnostic captures

The opt-in capture tool saves resolved pixels and fitted characters from one GPU submission.
It uses the production scene, composition, and fitting passes.
Capture staging storage counts toward the existing frame budget.
Ordinary terminal rendering does not copy or read back source samples.

After building `avatar-native` and the Debug App, run:

```sh
dotnet fsi tools/Avatar/capture.fsx -- --model /absolute/model.pmx --output artifacts/avatar-quality/run-01
```

Use `--toons` for shared Toon textures and `--profile` for an existing studio material profile.
Use `--gpu`, `--columns`, and `--rows` to select the adapter and sample grid.
The default grid is 80×24 cells, producing 640×384 pixel images.
Use `--motion-frames 0` to omit animation captures; the default records 100 frames at ten samples per second.
Use `--motion-profile` to supply the optional motion profile; the manifest records its path and hash.
Use `--motion-action idle|wave|nod|dance` and `--motion-view portrait|full` to select movement cases.
The motion sequence also changes gaze and camera yaw; defaults select a portrait wave.
The output directory must be absent or empty.

Each case produces source and reconstructed PNG images, packed cell JSON, and an ANSI frame.
The manifest records asset, source, runtime shader, and binary hashes with the renderer description.
The frame report records scene inputs and source-to-glyph error over model samples.
That error measures character reconstruction, not artistic quality.
The timing report measures ordinary managed rendering through GPU readback, with capture disabled after warmup.
It excludes worker communication, terminal writes, and physical presentation.

Reconstructed images use atlas coverage; they do not establish actual terminal font agreement.
Capture actual terminal screenshots separately when qualifying terminal presentation.

## Character fitting

The atlas describes foreground coverage within one terminal cell.
The renderer predicts each sample as `coverage * foreground + (1 - coverage) * background`.
Colors use the resolved RGB24 domain consistently for fitting, quantization, and error measurement.
The default templates were sampled from Fairfax HD in a 64×128 cell at a 128-pixel font size.
They cannot predict another font's rendered coverage exactly.
The renderer always uses the packaged atlas.
FreeType rendered unhinted grayscale with baseline 96; area averaging produced 8×16 coverage.
Frame rendering does not scan fonts or measure glyph coverage.

Each GPU search evaluates every template in the curated atlas directly.
Equal fitting scores select the lowest atlas index; no runtime deduplication table is required.
Equal horizontal coverage runs merge vertically into rectangles before upload.
Integral-image sums evaluate these rectangles exactly; coverage samples and the fitting objective remain unchanged.
Binary templates use exact integer region statistics.
Other templates use bounded two-color least squares, including all four color-domain boundaries.
Candidate colors are rounded to RGB24 before ranking.
Floating-point score evaluation can affect near ties.
The optional oracle compares these results with an independent integer-color search.

Temporal selection compares reconstructed samples, including foreground and background colors.
When reuse needs a fitted bound, an independent solve establishes the current frame's minimum fitting error.
A second solve gives equal weight to current samples and the previous displayed reconstruction.
This penalizes visible jumps across all candidate characters, rather than only preferring the previous character.
The selected reconstruction may add at most 25 percent of the independent error, or 1536 RGB8 squared-error units per cell.
The larger allowance applies; direct residuals enforce this bound against the current samples.

The previous displayed reconstruction wins whenever it meets this bound.
If its residual fits the fixed 1536-unit allowance, the renderer skips both searches.
Otherwise, the independent solve establishes the full bound before the renderer decides whether to search temporal candidates.
Unchanged samples reuse their output; material picking updates independently.
Scene resets discard history.
Animation, camera movement, and source pixels remain unchanged.

`glyphs.bin` uses little-endian words and a versioned header.
The header contains magic `0x414C5447`, version `2`, record count, and record stride `144`.
Each record contains a Unicode scalar, origin (`0` geometric, `1` imported), width `8`, and height `16`.
Its remaining 128 bytes contain row-major coverage.
Both managed and native readers reject other atlas versions and grid dimensions.
Records have strictly increasing codepoints; the first record is an empty U+0020 template.
The one-MiB file budget bounds allocation and search work; GPU buffer limits also apply.

Managed admission rejects control, format, combining, unassigned, and non-single-column characters.
Width checks use the same rule as terminal layout.
Frame decoding accepts only codepoints from the admitted atlas.
An invalid atlas disables the avatar through the normal renderer failure path.

To update the repertoire, edit `tools/Avatar/curated-font-samples.json`, then run `avatar-glyphs` and rebuild App.
Restart clients that loaded an earlier atlas.
The source requires version `2`, width `8`, height `16`, nonempty source attribution, and a `glyphs` array.
Each glyph supplies a hexadecimal `codepoint` and exactly 128 integer coverage values between 0 and 255.
Records must be ordered and unique, starting with an all-zero U+0020 baseline.
Other records must contain nonzero coverage and pass scalar, width, and private-use checks.
Generation fails on invalid input; it does not resample or filter the selected templates.
Keep font attribution and license notices with derived coverage data.

For hardware fitting checks, configure the native build with `-DGALATEA_AVATAR_CHECKS=ON` and build the `check-glyphs` target.
Run that executable with the shader directory and an optional GPU selector:

```sh
artifacts/avatar-native/wgpu-build/check-glyphs src/Galatea.App/Avatar/Assets/shaders
```

The check exercises every template against synthetic samples, including saturated, flat, low-contrast, diagonal, and random colors.
It uses the production loader and shader, with an independent CPU oracle for quantized color fitting.

After the native and Debug App builds, run the temporal hardware regression:

```sh
dotnet fsi tests/Avatar/check-stability.fsx
artifacts/avatar-native/wgpu-build/check-studio artifacts/avatar-native/wgpu-build/studio.bin
```

The temporal check preserves moving contours and verifies the current-frame error bound, static repeatability, and camera discontinuities.
The studio check compares every generated coefficient with the original integration.
