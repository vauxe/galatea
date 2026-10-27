# Terminal avatar

The optional avatar appears above the real conversation and composer.
It uses the same client connection, Session selection, and message submission as the ordinary terminal client.
It generates no replies and sends no model requests.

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
    "render_fps": 0,
    "output_fps": 0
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
| `materials` | Optional absolute studio profile path, matching the model name and material names |
| `gpu` | Optional adapter selector: `auto`, `discrete`, or an adapter-name substring |
| `lighting` | `studio` by default; `authored` uses the model's authored lighting without a studio profile |
| `render_fps` | Render ceiling; omitted or zero means uncapped |
| `output_fps` | UI output ceiling; omitted or zero means uncapped |

With studio lighting and no `materials` field, the renderer uses generic lighting and the model's own material properties.
Model-specific material profiles are user-supplied.
The `materials` field requires `lighting` to be `studio`.
The removed `poses` field is rejected; delete it from existing avatar preferences.

Rates must be finite and either zero or at least one FPS.
These ceilings do not specify physical screen refresh.
Unknown or duplicate avatar fields fail preference loading.
Missing assets or GPU initialization failures disable the avatar and report a client notice.
The conversation remains available.

## Interaction

The conversation reserves space for normal input padding, status, required controls, and at least four reading rows.
The composer grows with explicit newlines or wrapped text, up to six visible input rows.
The avatar uses the remaining height, with no fixed maximum stage height.
It requires at least 60 columns and 13 remaining rows.
Insufficient space hides the avatar and suspends rendering before reducing the conversation area.
Client panels, settings, and other work views temporarily use the full terminal.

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
| F9 | Toggle help and renderer information |

These shortcuts operate while the avatar is visible; configured client shortcuts and focused editor bindings take precedence.
Click the avatar to focus its canvas.
With canvas focus, Tab switches framing, Ctrl+arrows orbit or zoom, and Alt+arrows pan.
Enter or Esc returns focus to the composer without sending its draft.

The overlay shows framing, action, expression, render rate, and render duration.
The rate counts GPU frames; it does not measure physical screen refresh.
Set `GALATEA_FRAME_METRICS` to an output file before launch to record frame timing on exit.
The recorder retains the last 4096 observations of newly selected avatar frames that produce terminal output.
Its timestamps end at write completion, not physical presentation.

Mouth animation follows provisional assistant text in the selected conversation.
Reasoning and tool output do not trigger it.
This visual activity indicator generates no audio and does not perform speech lip synchronization.
Switching Sessions updates the indicator without changing backend work.

## Ownership and frame flow

`Avatar` is a module group inside `Galatea.App`; it has no Runtime dependency.
`Tui.AvatarView` adapts client state to scene inputs and owns the renderer's lifetime.
The existing terminal host owns input, focus, layout, and ANSI output.

These arrows show runtime data:

```text
Client events -> selected conversation + camera state
                                |
                        immutable render input
                                |
                     worker -> pose -> GPU passes
                                |
                      latest completed frame [1]
                                |
                    UI selects compatible result
                                |
                   character image + hit information
                                |
                  conversation layout -> ANSI writer
```

The worker evaluates animation from monotonic time and uploads reusable pose buffers.
GPU passes perform Morph and skinning, lighting, transparency composition, and character fitting.
Only packed characters, colors, and picking data return to the CPU from GPU rendering.
The bridge reads character frames asynchronously.
Pending readback yields through cancellable one-millisecond waits and has a ten-second timeout.

Replacing an unconsumed completed frame returns its pooled buffer.
The UI copies selected results into immutable images before releasing pooled ownership.
Discrete scene changes and viewport dimensions must match before selection.

The [shared rendering contract](client-architecture.md#rendering) owns terminal queues, successful-frame commits, and run lifecycle.
The worker stops before GPU resources are released.
A render failure stops avatar production and displays a notice without stopping the conversation.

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

PMX uses clockwise front faces.
Single-sided materials reject backfaces in color, picking, and shadow passes.
Double-sided materials retain both faces and reverse backface shading normals.

Viewport targets and their compute buffers have a combined 512 MiB allocation budget.
The native renderer checks this budget before allocating resized targets.
Model assets, the fixed shadow map, and driver overhead are separate.
Exceeding an asset or frame budget disables the avatar with a client notice.

The PMX importer supports BDEF1, BDEF2, and BDEF4; SDEF uses linear-blend approximation.
Unsupported skinning types fail loading.
Procedural animation uses bones and vertex Morphs; other Morph categories are skipped.
Animation binds common Japanese MMD bone and expression names; missing bindings skip the corresponding motion.
Animation adds no rotations specific to fingers or hair; these bones retain model-defined inheritance.
Portrait framing targets the rest-position head bone, or estimates a target from mesh bounds when that bone is absent.
Material names do not classify body parts or change outlines, lighting, or framing.

The `avatar-glyphs` build target reproduces the committed glyph table from retained source and geometric templates:

```sh
dotnet run --project tools/Build -- --target avatar-glyphs
```

Chafa-derived templates retain their LGPL notices; the application does not load Chafa or GLib.
The native renderer uses pinned wgpu-native and retained DirectX declaration headers.
Their notices are shipped with the avatar assets.

Both avatar targets run inside the existing F# build tool and require no Python installation.
The `avatar-native` target uses a committed or explicitly supplied archive hash.
CI reproduces the glyph table and builds the Linux x64 bridge separately from managed checks.
After building the bridge and Debug App, run the optional hardware checks:

```sh
dotnet fsi tools/Avatar/check-renderer.fsx
```

These checks use synthetic geometry to verify sidedness, transparency, lighting, picking, shadows, and frame-budget rejection.
[Implementation status](status.md#terminal-rendering-and-performance) records platform qualification and remaining limits.
