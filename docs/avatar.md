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

4. Start the terminal client:

```sh
dotnet run --project src/Galatea.App -c Release --no-build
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
| `motion` | Optional absolute [secondary-motion profile](#secondary-motion) or `.vmd` motion clip path, or `authored` to derive springs and colliders from PMX rigid bodies and joints |
| `font` | Optional absolute TTF or OTF font path for runtime 8×16 glyph coverage calibration |
| `graphics` | `auto` by default (or `false` when `glyphs` is `braille`); `true` or `auto` enables pixel graphics using Kitty PNG when the terminal answers the startup `a=q` Kitty graphics probe (or advertises direct Kitty support outside ConPTY), Sixel when the terminal advertises Sixel (`DA1 ;4`, `WT_SESSION`, or known Sixel terminal names), and falls back to character rendering when neither protocol is available (such as inside `tmux`/`screen` or plain xterm); `false` selects character rendering directly; `kitty` or `sixel` selects that protocol explicitly while preserving cell hit-testing |
| `glyphs` | `full` by default; `braille` renders colored Unicode Braille characters (`U+2801`–`U+28FF` and `U+0020`) using `2×4` subcell occupancy, screen-continuous `4×4` Bayer halftone dithering, local edge contrast, and bit-level temporal hysteresis (cannot be combined with enabled `graphics`) |
| `layout` | `split` by default; `cinema` gives the stage ~75% viewport height above a compact bottom dialog strip; `full` fills the terminal above a 1-row subtitle/control strip and automatically expands a bottom composer when typing |
| `gpu` | Optional adapter selector: `auto`, `discrete`, or an adapter-name substring |
| `render_fps` | Render ceiling; defaults to 60 FPS (bounded to 30 FPS for Kitty PNG and 24 FPS for Sixel streams when positive to prevent PTY/ConPTY pipe saturation); zero means uncapped |
| `output_fps` | UI output ceiling; defaults to 60 FPS; zero means uncapped |

With no `materials` field, humanoid rigs (`頭` plus torso hierarchy and at least three materials) automatically receive deterministic topological material roles and anime optical parameters (`face`, `eye`, `hair`, `skin`, `cloth`, `metal`, and occluded eyebrow/eyelash `seeThrough` transmission) derived strictly from bone weights, facial Morph displacements, dynamic rigid bodies, head-space bounds, and sampled texture chromaticity without inspecting material names; non-humanoid or minimal fixtures fall back to generic anime-cel key shading. The renderer always uses the studio pipeline with soft PCSS shadows, studio reflections, lossless PMX `.spa`/`.sph` sphere-map luster fusion, paired-sample contact AO, selective HDR bloom, AgX tone mapping, interior same-material subpixel luma-contrast anti-aliasing, foreground-protected `Close` portrait bokeh depth-of-field, screen-space silhouette rim light, and 4× MSAA inverted-hull geometry outlines modulated by authored PMX per-vertex `EdgeScale`.
Inferred roles add Toon bands only to materials without a PMX Toon texture.

Studio diffuse follows MMD's self-shadow shading for materials with a PMX Toon texture.
The terminator is `saturate(3 * N·L)`, and the Toon texture's bottom row is the shadow color.
The renderer keeps that color's hue but limits its linear luminance to 0.55, so light Toon ramps still model form under the key light.
Cast shadows blend diffuse toward the same shadow color instead of darkening it toward black.
A profile `toon` band, an `sdfMap`, or the analytic facial SDF replaces the terminator; without an explicit `shadeColor`, those also use the Toon shadow color.
The default key light favors the front of the model.
Diffuse fill and restrained shadows keep facial features readable in small character grids.
Model-specific material profiles are user-supplied.
The removed `lighting`, `poses`, and experimental `display` fields are rejected; delete them from existing avatar preferences.

Rates must be finite and either zero or at least one FPS.
Existing explicit rate values remain unchanged.
These ceilings do not specify physical screen refresh.

Unknown or duplicate avatar fields fail preference loading.
Missing assets or GPU initialization failures disable the avatar and report a client notice.
The conversation remains available.
The renderer starts in a separate process when the first visible frame is requested.
Model loading and GPU initialization do not block conversation input.
The avatar reports loading until its first frame arrives.
The PMX loader requires finite vertex attributes and skin weights, and computes height from the distance between the lowest and highest vertices.
A model must have positive finite height.
Repeated texture paths share one decoded image.

## Material profiles

Profiles bind to exact PMX bytes and explicit material indices. They cannot exceed one MiB.

```json
{
  "model": "Example character",
  "modelSha256": "<64 hexadecimal SHA-256 digits of the PMX file>",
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

Replace the example digest, model name, and material array with values from the selected asset.
Every material requires one unique zero-based index, its exact name, and a role.
Repeated names are valid because indices identify materials.
The digest binds PMX bytes; it does not bind external textures.
Diagnostic manifests record texture hashes separately.
Profiles reject unknown fields, duplicate fields, missing entries, and mismatched asset metadata.

Roles supply artistic starting values; they do not infer material names or generate control textures.
Every role supplies defaults for physical and stylized parameters:

| Role | Roughness | Metalness | Reflectance | Wrap | Authored blend | Anisotropy | Clear coat | Normal smooth | Self shadow |
|---|---|---|---|---|---|---|---|---|---|
| `generic` | 0.5 | 0 | 0.04 | 0 | 0.25 | 0 | 0 | 0 | 1 |
| `face` | 0.55 | 0 | 0.03 | 0.2 | 0.15 | 0 | 0 | 0.88 | 1 |
| `skin` | 0.55 | 0 | 0.03 | 0.2 | 0.15 | 0 | 0 | 0 | 1 |
| `eye` | 0.2 | 0 | 0.04 | 0 | 0.65 | 0 | 0.5 | 0 | 1 |
| `hair` | 0.4 | 0 | 0.04 | 0 | 0.1 | 0.6 | 0.2 | 0 | 1 |
| `cloth` | 0.72 | 0 | 0.035 | 0 | 0.1 | 0 | 0 | 0 | 1 |
| `metal` | 0.3 | 1 | 0.04 | 0 | 0 | 0 | 0 | 0 | 1 |

Optional physical overrides are `roughness`, `metalness`, `reflectance`, `wrap`, `authoredBlend`, `anisotropy`, `anisotropyRotation`, `clearCoat`, and `clearCoatRoughness`.
Roughness and coat roughness accept 0.08 through 1; anisotropy accepts 0 through 0.9.
Rotation accepts radians within ±6.283186; other values accept 0 through 1.
All values must be finite.
Rotation defaults to zero; coat roughness defaults to 0.2.
`authoredBlend` mixes the authored Toon/Sphere appearance into physical studio shading.

Materials also accept optional stylized and microsurface controls:
- `normalSmooth` (`0` through `1`): blends deformed surface normals toward an eye-centered cranial proxy normal during diffuse and Toon evaluation, suppressing mesh-facet shadows across cheeks and nose bridges (`0.88` default on `face`).
- `selfShadow` (`0` through `1`): scales shadow-map darkening on the receiver; `face` and `eye` materials additionally suppress coarse depth-map self-acne when a head bone is present so facial lighting relies on smooth SDF and bangs drop shadows.
- `subsurface` (`0` through `1`) and `subsurfaceColor` (three sRGB components `0` through `1`): add a warm scattering band along the light-to-shade terminator and thin-surface backlight. `face` and `skin` default to `0.32` and `0.28` with `[0.94, 0.30, 0.24]`.
- `sheen` (`0` through `1`) and `sheenColor` (three sRGB components `0` through `1`): add a Charlie microfiber grazing sheen lobe for cloth, velvet, and hosiery (`0.22` default on `cloth`).
- `hairSpecular` (`0` through `2`) and `hairShift` (`-1` through `1`): add dual-lobe shifted Kajiya-Kay strand highlights with sawtooth strand-lock modulation and a subtle crown-to-tip depth gradient (`0.78` and `0.12` defaults on `hair`).
- `irisDepth` (`0` through `0.5`): applies concave tangent-space UV parallax, upper-eyelid cool cast shadow, clean sclera preservation, luminance-headroom lower-iris caustics, and dual cornea catchlights (`0.24` default on `eye`).
- `outlineTint` (`0` through `1`): blends chroma-boosted local surface albedo into both 4× MSAA inverted-hull geometry outlines (extruded along position-welded smooth normals and PMX per-vertex `EdgeScale`) and eight-neighbor internal depth/material crease lines.
- `seeThrough` (`false`/`true` or `0` through `1`, defaulting to `0` in explicit profiles and `0.28` when `true`): renders front-facing eyebrows and upper eyelashes occluded by front hair (`WGPUCompareFunction_Greater` inside the 4× MSAA pass without depth writes, gated by head-forward and surface-normal view cosines) at controlled premultiplied opacity.

Materials optionally accept a `toon` object for animation-style diffuse shading:

```json
"toon": {
  "shadeColor": [0.82, 0.65, 0.68],
  "shift": 0.1,
  "softness": 0.25,
  "weight": 0.7
}
```

Add this object to explicitly selected entries; roles do not enable it automatically.
`shadeColor` requires three finite sRGB components between zero and one.
The renderer decodes this tint into linear space and multiplies it by the material's diffuse color.
`shift` moves the light-facing threshold and accepts minus one through one; its default is zero.
Positive shifts enlarge the lit region.
`softness` sets the transition half-width in normal-light dot-product units, from zero through one; its default is 0.2.
Screen derivatives provide minimum filtering, including when softness is zero.
`weight` blends wrapped diffuse with the tinted band, from zero through one; its default is one.
An absent object or zero weight retains the existing diffuse response.

The band modifies direct diffuse shape shading. Inside cast shadows, the band blends toward its shade color.
Fill, rim, specular, clear coat, reflections, and the final authored blend retain their existing calculations.
An optional `sdfMap` supplies a head-aligned facial shadow threshold texture (red channel, horizontally mirrored when the key light crosses the head's sagittal plane) that replaces geometric normals inside the `toon` band; when no `sdfMap` is bound on a `face` material with a valid head bone, the shader evaluates a real-time 3D analytic facial SDF in eye-centered head space with a yaw-adaptive cheek terminator and under-eye lit triangle.

An optional `paintColor` supplies three sRGB components between zero and one.
`paintWeight` blends decoded pigment into unpremultiplied texture RGB in linear space, before material tint and lighting.
It defaults to one when `paintColor` exists; otherwise, paint remains disabled.
`paintWeight` requires `paintColor` and accepts finite values from zero through one.
Texture alpha still controls transparency, picking, and shadows.
Use this override to replace baked lighting on uniformly painted surfaces; retain texture color where it carries intentional detail.

Optional `roughnessMap`, `normalMap` (with `normalStrength` from `0` through `2`, defaulting to `1`), and `sdfMap` paths resolve relative to the profile.
Each auxiliary map allows up to 4096 by 4096 pixels, uses clamp-to-edge addressing and linear filtering, and counts toward the shared 256 Mi-pixel texture budget.
UV derivatives supply tangent frames for anisotropy, normal maps, and iris parallax; degenerate UVs select isotropic unperturbed shading.

Lighting requires a nonzero three-component direction and finite bounded values.
Key accepts 0 through 8; fill accepts 0 through 4; rim accepts 0 through 2.
Shadow accepts 0 through 1; exposure accepts greater than zero through 8.
Direction components cannot exceed 100000 in magnitude.
Lighting optionally accepts `reflection` (`0` through `4`), `sourceRadius` (`0` through `0.35` radians), `ao` (`0` through `2`), `bloom` (`0` through `3`), and `hairShadow` (`0` through `2`), each defaulting to zero.
Reflection controls a procedural HDR studio environment with three softboxes, aligned with the key light.
The renderer loads a prefiltered GGX environment and split-sum BRDF table when reflections are active.
`ao` applies paired-sample screen-space contact ambient occlusion without dark background halos.
`bloom` extracts HDR highlights above luminance `0.88`, filters them through up to five downsampled levels starting at half resolution, accumulates the levels back to half resolution, and composites glow over occupied character samples so empty stage cells retain exact terminal background colors.
`hairShadow` projects an eight-tap screen-space light-direction depth offset from `hair` materials onto underlying `face` and `eye` receivers, while positive `rim` also adds a depth-offset screen-space warm-key and cool-kick silhouette rim light along foreground depth discontinuities.
The resolve pass always applies AgX inset-matrix gamut compression and filmic S-curve highlight rolloff before sRGB quantization so bright highlights retain hue saturation.

The shadow volume tightens around `UpperBody` and `Close` framings to concentrate depth texels on portrait features and snaps light-space bounds to integer shadow texels so subtle breathing and camera pans do not shimmer.
The shadow filter uses geometric receiver normals, receiver-plane depth correction, 16 golden-angle Vogel disk blocker samples, and 16 comparison samples for distance-dependent soft shadows without rectangular grid banding.
Blocker depth correction uses the center of the sampled integer texel, capped at 32 shadow texels; zero `sourceRadius` collapses the penumbra to a tight minimum filter radius.

Before authoring a profile, inspect material indices, normals, UV orientation, alpha boundaries, and representative animated poses.
Use derived asset copies for repairs and retain their source terms.
Judge eye paint, hair reflections, skin, and clothing under the same lighting.
Save front, side, and moving comparisons before accepting an override.

## Secondary motion

An optional `motion` setting enables secondary bone dynamics or `.vmd` motion-clip playback.
Setting `"motion": "authored"` converts dynamic PMX rigid bodies (`mode > 0`) and their 6DOF spring joints into up to 256 bounded bone springs (including multi-link curved-hair chains, free-hanging T-pose joints, and up to 256 horizontal sibling skirt/cloth cross-joint distance constraints) and converts kinematic (`mode = 0`) or locked non-simulated rigid bodies (excluding planar Bullet guard walls and internal hair-root anchors masked out by descendant chains) into up to 96 sphere or capsule colliders.
Supplying an absolute `.vmd` path loads a bounded MMD Vocaloid Motion Data v1 or v2 clip (`<= 64` MiB, up to `500,000` Shift-JIS bone and Morph keyframes, 30 FPS looping playback with cubic Bezier channel interpolation) and automatically pairs it with `"authored"` secondary physics; morph-only `.vmd` presets retain procedural idle posture while bone-driven `.vmd` clips preserve procedural blinking and expressions on tracks not overridden by the clip.
Alternatively, supplying an absolute JSON profile path binds explicit springs and capsules to exact PMX bytes and bone indices.
Motion loads before GPU initialization.
Without it, unbound bones retain their authored rest rotations.
JSON profiles cannot exceed 128 KiB. Unknown fields, duplicate fields, and mismatched bone names fail loading.

```json
{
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
Primary pose evaluation runs first; spring rotations then propagate in topological parent-to-child order so multi-link chains articulate naturally.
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
Collision projection resolves closest segment-to-capsule intersections across the full spring link from pivot to tip.
Mesh surfaces, spring-to-spring self-collision, and incompatible constraints have no penetration guarantee.
This bounded bone solver approximates PMX rigid-body chains without running a full rigid-body contact engine.

Procedural animation combines multi-harmonic breathing, subtle torso sway, eye micro-saccades, asymmetric fast-close/smooth-open blinks with periodic double-blinks, and four-vowel (`あ`, `い`, `う`, `え`) speech envelopes.
Speech controls vowel Morphs while active; emotional vowels resume afterward.
Blinks suppress competing surprise and calm eyelid Morphs during closure.
Pose evaluation expands Group Morphs, applies Bone Morphs, propagates rotation and translation grants, and solves bounded CCD IK chains with per-link Euler angle limits.

## Interaction

The conversation reserves space for normal input padding, status, required controls, and at least four reading rows.
The composer grows with explicit newlines or wrapped text, up to six visible input rows.
Stage placement adapts to viewport geometry and the selected `AvatarStageMode` (`avatar.layout`, the clickable `[Split]`/`[Cinema]`/`[Full]` pill in the stage footer bar, background double-click, or `Stage layout` in `/` and `Ctrl+P`) through `AvatarLayout`:
- `Split` (default): on wide viewports (`>= 110` columns and `>= 18` rows), `LeftStage` allocates `44%` of terminal width (`32`–`112` columns while preserving at least `66` conversation columns) without a vertical divider rule. On medium viewports (`60`–`109` columns) with at least `12` rows remaining above the minimum conversation area, `TopCameo` expands up to half the viewport height and yields height as the multiline composer grows.
- `Cinema`: on viewports with `>= 60` columns and at least `12` rows above a compact bottom dialog strip (`25%` height, bounded to `12`–`15` rows), `TopCameo` spans full terminal width across ~`70%`–`80%` of the screen while keeping live conversation reading and the composer docked below.
- `Full`: `FullStage` fills the terminal above a 1-row footer strip that displays live assistant subtitles or a `Type anywhere or click here to message Galatea…` prompt alongside clickable mode and layout pills. Typing any text, pasting, clicking the prompt, or pressing `Enter` automatically expands the bottom composer without leaving `Full` mode; submitting the message (or pressing `Esc` on an empty composer) collapses the composer back to the full-screen stage, while pressing `Esc` on `FullStage` or clicking `[Full]` returns to `Split`.
- `Hidden`: insufficient width or height, or `BottomSheet` panels hide the avatar and pause its animation clock before crowding the conversation area.

When `width >= 28` and `height >= 7`, the bottom row of the stage sits outside the 3D pixel rectangle so Sixel and Kitty graphics never occlude its controls. In `Split` and `Cinema` modes this strip shows mouse guidance (`Drag orbit · Right-drag pan · Scroll zoom`) on the left and clickable `[Chars]`/`[Braille]`/`[Graphics]`, `[Split]`/`[Cinema]`/`[Full]`, and contextual `[Reset]` (shown whenever the camera moves away from its default pose) pills on the right.

When no GPU avatar stage is active, empty zero-state conversations and active spine tips render a deterministic pure-CPU `2×4` Braille oscilloscope and formant waveform (`OscilloscopeView`) driven by the same six choreography states (`Idle`, `Thinking`, `Tool`, `Streaming`, `Question`, `Failed`).

Session-state choreography drives gaze, expression, and nodding cues automatically from the selected Session snapshot (`Idle`, `Thinking`, `Tool`, `Streaming`, `Question`, `Failed`). The avatar registers no dedicated global shortcut keys, avoiding conflicts with terminal emulators and multiplexers.

| Input | Action |
|---|---|
| Click `[Chars]` / `[Braille]` / `[Graphics]` pill | Cycle live render mode (also in `/` or `Ctrl+P` → `Render mode`) |
| Click `[Split]` / `[Cinema]` / `[Full]` pill | Cycle stage layout (also via background double-click or `Stage layout`) |
| Click `[Reset]` pill or double-click character | Restore the default camera |
| Left drag | Orbit camera |
| Right drag or `Shift` + left drag | Pan camera |
| Mouse wheel | Zoom camera in or out |
| Click character head / body | Update gaze and trigger a happy nod or wave |
| Type anywhere / click prompt in `Full` mode | Expand bottom composer in-place; submitting collapses back to `Full` |
| `Ctrl+P` → `Avatar: Diagnostics` | Toggle renderer FPS and diagnostic overlay |

Typing ordinary text while the stage has focus forwards input directly into the composer so mouse camera adjustments never block conversation typing. When the stage canvas has focus in `Split` or `Cinema`, `Arrows` orbit, `Shift+Arrows` pan, `+`/`-` zoom, `Tab` cycles framing, `Space` pauses or resumes animation, and `Esc` returns focus to the composer.

By default the stage renders clean artwork without HUD text (`PAUSED · Space` or loading labels appear only when paused or awaiting frames). Choosing `Avatar: Diagnostics` in `/` or `Ctrl+P` toggles the diagnostic overlay showing framing, action, expression, render rate, and render duration.
The rate counts GPU frames; it does not measure physical screen refresh.
Render duration includes communication with the renderer process; the first frame also includes initialization.
Set `GALATEA_FRAME_METRICS` to an output file before launch to record frame timing on exit.
A metrics write failure does not prevent shutdown.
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

`Avatar` is a module group inside `Galatea.App`; it has no agent core dependency.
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
The renderer evaluates the captured scene and uploads reusable pose and dynamic Material Morph buffers.
GPU passes perform Vertex and primary UV Morphs, skinning, opaque rasterization, two-pass ordered MSAA premultiplied alpha blending (backfaces first, then frontfaces), optional multi-level HDR bloom, screen-space resolve, linear-light downsampling, and character fitting.
Scene, bloom, and resolve passes run on supersampled targets; [frame targets](#resources-and-builds) define the scale.
Downsampling box-filters each 8×16 sampling-grid pixel from its supersampled samples and takes picking data from the covered sample nearest its center.
Ordinary terminal rendering returns only packed characters, colors, and picking data to the CPU.
When pixel graphics rendering is active (`graphics` set to `true`, `auto`, `kitty`, or `sixel`, or toggled live through `Render mode`), the worker instead reads back resolved pixels alongside packed hit-testing cells and encodes either a Sub-filtered ZLib PNG payload for Kitty (`a=T,f=100,i=42,q=2` across 2048-byte `q=2` chunks) or an adaptive 64-color RLE Sixel DCS stream (`ESC P 0;1;0 q " 1;1;Ph;Pv ... ESC \`).
Both formats carry pixels at the terminal's logical `CSI 16 t` cell-pixel dimensions (8×16 when unreported), area-filtered on the GPU from the supersampled targets (or bilinearly interpolated when the capped targets are smaller) and scaled down uniformly to at most 8,388,608 pixels and 8192 pixels per side.
Hit-testing cells still come from the 8×16 sampling grid.
`FrameOutput` closes DEC mode 2026 synchronized text updates before streaming graphics payloads so terminal sync buffers never overflow mid-frame, deletes Kitty image `42` or repaints uncovered cells to erase Sixel whenever a mode transition, resize, or modal scrim removes the graphic, and wraps bottom-edge Sixel output in `?8452h`/`?8452l` so full-height stages do not scroll the alternate screen.
The child sends frames to the client through a private pipe restricted to the same user.
On macOS the pipe uses a short absolute path under `/private/tmp` within the Unix socket address limit.
Only one frame request can be outstanding; there is no frame request backlog.
The client checks the frame kind, dimensions, and lengths, and requires each packed glyph to occupy one column. It verifies the PNG signature in Base64 Kitty payloads and requires a nonempty printable ASCII body within the Sixel DCS framing.

Inside the renderer process, the bridge reads character frames asynchronously.
Pending readback uses nonblocking driver polls with short native sleeps.
Sleep requests increase from 25 to 200 microseconds within each two-millisecond slice after an immediate completion poll.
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
If disposal overlaps initialization or frame I/O, it closes the connection and cleans up the worker directly.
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
The [process boundary](execution.md#avatar-renderer) defines the helper's authority.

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

All model textures, shared Toon textures, retained color-map copies, and auxiliary profile maps share a 256 Mi-pixel budget.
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
Rebuild the native renderer and App together after changing this interface.

PMX uses clockwise front faces.
Single-sided materials cull backfaces in hardware across color, picking, and shadow passes, while guaranteed-opaque materials use discard-free fragment entry points to preserve hardware Early-Z.
Double-sided materials retain both faces and reverse backface shading normals.
The renderer records alpha bounds across every uploaded texture mip level.
It skips material draws whose alpha bounds cannot reach the pass's accepted range.
Borderline bounds retain the draw to accommodate sampler precision differences.

Viewport targets and their compute buffers have a combined 512 MiB allocation budget.
The native renderer checks this budget before allocating resized targets.
Render targets use an integer supersampling scale of the 8×16 sampling grid: 2 for character, Braille, and capture output, and up to 3 for pixel graphics when the cell pixel size exceeds twice the grid.
The renderer lowers the scale until supersampled targets stay within 2,400,000 pixels, the frame budget, and GPU texture and storage limits; large grids render at scale 1.
Model assets, fixed lighting textures, and driver overhead are separate.

Shadow targets and pipelines are allocated only when shadow strength is positive.
Disabled shadows use one-pixel binding placeholders and allocate no shadow pipelines.
Enabled shadows use one 2048-square `Depth32Float` map (16 MiB) and one 2048-square `RGBA8Unorm` packed depth target (16 MiB) for single-map PCSS blocker searches, separate from the viewport allocation budget.

The native build generates `studio.bin` from `tools/Avatar/studio-assets.c`.
App packages this asset beside its shaders.
The header stores the fixed magic `0x31545347`, the mip-level count, and three zero bytes.
The renderer loads prefiltered reflections and the BRDF table; it performs no runtime integration.
The loader rejects missing, malformed, or non-finite data and disables the avatar through the existing failure path.
Enabled environment textures and their BRDF table use less than 0.5 MiB, excluding driver overhead.
Exceeding an asset or frame budget disables the avatar with a client notice.

The PMX importer supports BDEF1, BDEF2, BDEF4, and SDEF.
Unsupported skinning types fail loading.
Procedural animation evaluates Group, Vertex, Bone, primary UV, and Material Morphs alongside rotation and translation grants and bounded CCD IK chains; additional UV channels (`UV1`–`UV4`), Flip Morphs, and Impulse Morphs are skipped.
Animation binds common Japanese MMD bone and expression names; missing bindings skip the corresponding motion.
Secondary motion uses either an explicit indexed bone profile or `"motion": "authored"` rigid-body and joint conversion; it does not classify fingers or hair by name.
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
They also isolate environment reflection energy, roughness response, reproducible soft shadows, and zero-radius behavior.
An unobstructed curved receiver checks false self-shadowing, separately from the reference character's layered contact regions.
With `GALATEA_AVATAR_CHECKS=ON`, CMake builds `check-studio` for deterministic HDR prefilter and BRDF integration checks.
Run that executable after changing environment generation; it requires no GPU.
The character stability check compares animated substitutions with independent fitting while enforcing the current-frame error bound:

```sh
dotnet fsi tests/Avatar/check-stability.fsx
```

For ownership or shutdown changes, also run the [renderer lifetime check](#renderer-lifecycle).
[Implementation status](status.md#terminal-rendering-and-avatar) records platform qualification and remaining limits.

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
Use `--glyphs full|braille` to select either the full character repertoire or colored Braille mode.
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
When `avatar.font` supplies an absolute TTF or OTF path, `FontAtlas` rasterizes the admitted repertoire from that font via SkiaSharp at startup (`64×128` supersampled into `8×16` coverage) and uploads the calibrated atlas; otherwise, the renderer uses the packaged Fairfax HD atlas.
Frame rendering does not scan system fonts or measure glyph coverage per frame.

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
Discrete scene resets and camera jumps exceeding 0.35 radians discard history, while continuous small camera drags retain temporal history.
Animation, camera movement, and source pixels remain unchanged.

`glyphs.bin` begins with three little-endian words. They contain magic `0x414C5447`, record count, and record stride `144`.
Each record contains a Unicode scalar, origin (`0` geometric, `1` imported), width `8`, and height `16`.
Its remaining 128 bytes contain row-major coverage.
Both managed and native readers validate the header, file length, and grid dimensions.
Records have strictly increasing codepoints; the first record is an empty U+0020 template.
The one-MiB file budget bounds allocation and search work; GPU buffer limits also apply.

Managed admission rejects control, format, combining, unassigned, and non-single-column characters.
Width checks use the same rule as terminal layout.
The renderer builds its glyph candidates from the admitted atlas.
An invalid atlas disables the avatar through the normal renderer failure path.

To update the repertoire, edit `tools/Avatar/curated-font-samples.json`, then run `avatar-glyphs` and rebuild App.
Restart clients that loaded an earlier atlas.
The source requires width `8`, height `16`, nonempty source attribution, and a `glyphs` array.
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
