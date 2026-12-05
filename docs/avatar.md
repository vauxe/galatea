# Terminal avatar

Galatea can render an optional character behind the terminal interface. Install a zero-GPU 2D companion pack or configure a local 3D PMX model. Both use the same stage director and never send model requests. Without an installed pack or configured model, the terminal keeps its native background and typographic landing canvas.

For rendering internals, material profiles, secondary motion schemas, native build requirements, and diagnostic captures, see [Avatar architecture](avatar-architecture.md). See [Implementation status](status.md#terminal-rendering-and-avatar) for GPU and terminal qualification limits.

## Use a 2D companion

Install packs through Step 1 of the [setup wizard](configuration.md#setup-wizard) (`galatea setup` or `/setup`, which displays size, artist attribution, and license before downloading pinned `companions-v1` release archives over HTTPS with SHA-256 verification and a cancellable progress bar), or manually place each pack in `<GALATEA_HOME>/companions/<id>/`, normally `~/.galatea/companions/<id>/` beside `tui.json`. Galatea never auto-downloads art packs on startup. The client only discovers this explicit preferences directory. It does not search the working directory. Restart, reload Config, or change the **Companion** character in Config to rediscover installed packs. Invalid packs are skipped with a warning.

Run `/config` and scroll to the **Client** section (or press `/` to filter):

- **Backdrop dim** controls how much occupied UI surfaces dim either backdrop (`0`–`100`, default `60`, saved as `backdrop_dim` in `tui.json` and omitted when `60`; `0` skips frosted scrims). Step by 5% live with `Left`/`Right`/`Space`, or press `Enter` (or click the value) to enter an exact integer.
- **Companion** cycles through `auto`, installed pack IDs in sorted order, and `off`.
- **Companion display** cycles through `chars`, `pixel`, and `braille`. Display values are case-insensitive. Older `auto`, `kitty`, and `sixel` values load as `chars`.
- **Companion color** switches between `color` (default) and `mono` in any display mode.
- **Companion emotes** toggles sweatdrops, sparkles, and sleep cues.

| display | appearance |
|---|---|
| `chars` (default) | Fits terminal glyphs to the sprite's shapes, gradients, and soft edges. |
| `pixel` | Uses half blocks with crisp alpha cutouts, selective outlines, and ordered dithering. |
| `braille` | Stipples dots over the backdrop. Bright tones draw more dots on dark backdrops and dark tones draw more on light backdrops. |

Over SSH, enable transport compression (`ssh -C` or `Compression yes` in `~/.ssh/config`) to reduce terminal bandwidth. Using `braille` or `mono` reduces redraw size further on low-bandwidth links.

Choices save atomically to `tui.json` and apply live. Existing preferences without `companion`, or with `companion: null`, use the defaults. Saves omit `color` when it is `color` and omit the entire object when all values are defaults. Use `"color": "mono"` with one of the three supported display values.

```json
{
  "companion": {
    "mode": "auto",
    "display": "chars",
    "emotes": true
  }
}
```

`auto` matches the active model, then provider, against each pack's case-insensitive `model_match` substrings. In a Channel, a streaming member takes priority over a running or waiting member with a known Session binding. Otherwise the active conversation supplies the model and provider. The fallback is the installed `deepseek` pack, then the first installed pack. `off` or an unresolved explicit ID leaves the native canvas visible.

At 20 columns by 8 rows or larger, the companion scales to fill the backdrop while keeping the head and face in view. Framing can crop the lower torso or art to the sides of the face. In very narrow viewports where the head limits the scale, the torso aligns to the bottom as far as the protected head allows. Poses, blinks, and emotes keep the same scale and position. Smaller viewports use the native canvas.

A configured PMX model takes precedence over 2D packs. In Config, **Companion** shows `inactive (3D set)` and the display, color, and emote choices are hidden. Clear **Avatar model** to restore the saved companion settings. Setting **Companion** to `off` also hides its display, color, and emote choices. If a discovered PNG becomes unreadable, the client disables that pack revision, shows a notice, and falls back to the native canvas. A hidden stage stays hidden. A failed revision stays disabled while reloads continue to find it. Both stages use the reported terminal palette when available and a dark stage palette otherwise. A missing or invalid bundled glyph atlas disables `chars` and shows a separate notice. The other companion modes remain available.

### Pack format

A pack contains `pack.json`, a license file, transparent RGBA PNG pose bases, and optional inner-face patches and emote overlays. Paths are relative to the pack root. Pack IDs use lowercase letters, digits, underscores, and hyphens; `auto` and `off` are reserved. Galatea reserves `.current` at the pack root for installation metadata. This minimal pack uses one pose for missing variants:

```json
{
  "schema_version": 1,
  "id": "deepseek",
  "display_name": "Example companion",
  "author": "Artist name",
  "license": "Artist-specified license",
  "license_file": "LICENSE.txt",
  "model_match": ["deepseek"],
  "canvas": {"width": 640, "height": 960},
  "face_rect": {"x": 240, "y": 100, "width": 145, "height": 128, "rotation_deg": 0},
  "poses": {"natural": "poses/natural.png"},
  "faces": {"natural": {"calm_open": "faces/natural/calm_open.png"}},
  "overlays": {"sparkle": "overlays/sparkle.png"}
}
```

The six pose keys are `natural`, `ponder`, `duty`, `proud`, `fluster`, and `doze`. `natural` is required. Missing poses use it. Face keys combine an emotion with `open`, `half`, `closed`, `lip_small`, `lip_wide`, or `lip_happy_open`. A bare emotion key supplies a fallback face. Patches use `face_rect` dimensions. Overlay keys are `sweatdrop`, `sparkle`, and `sleep_zzz`. See [Avatar architecture](avatar-architecture.md#companion-pipeline) for validation and rendering.

The code is MIT licensed. Optional character packs carry their own artist attribution and licenses. Installing a pack does not change its license or include its art under the code's MIT license.

## Enable the avatar

### 1. Build the native GPU renderer

From the repository root (Linux or macOS; requires the .NET SDK in `global.json`, CMake, a C11 compiler, C++17 on Linux, and `install_name_tool`/`codesign` on macOS):

```sh
dotnet run --project tools/Build -- --target avatar-native
```

Binaries and pinned `wgpu-native` dependencies stay under `artifacts/avatar-native/` and install nothing system-wide. For hosts without a built-in archive hash, set `GALATEA_WGPU_SHA256` to a reviewed official `wgpu-native` archive hash.

### 2. Build Galatea.App

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build src/Galatea.App/Galatea.App.fsproj -c Release --no-restore
```

### 3. Select a PMX 2.0 model

Either configure it inside the running terminal client or edit `<GALATEA_HOME>/tui.json`:

- **In the terminal client**: Run `/avatar` (or pick `avatar` in `Ctrl+P`) to open **Client** in Config focused on **Avatar model**, then press `Enter` to pick an absolute `.pmx` 2.0 file. Once a model is set, **Avatar display** and **Avatar color** appear in the same group. Changes validate, save atomically to `tui.json`, and apply live. Use **Clear** in the Model picker to disable the avatar.
- **In `tui.json`**:

```json
{
  "avatar": {
    "model": "/absolute/path/character/model.pmx",
    "display": "pixel",
    "color": "mono"
  }
}
```

| field | meaning |
|---|---|
| `model` | Required absolute path to a `.pmx` 2.0 model file |
| `display` | Optional output mode. The default `auto` uses `chars` over SSH/Mosh or in tmux/screen. Elsewhere it prefers Kitty PNG, then Sixel, then Chars. Explicit modes are `chars`, `pixel`, `braille`, `kitty`, and `sixel` |
| `color` | Optional. Use `color` (default) or `mono`. Mono follows the stage palette in every display mode |

Saves omit the default display and color fields. Unknown, duplicate, or legacy avatar fields (such as `motion` or `layout`) fail validation. Restart the client only when editing `tui.json` externally.

The renderer launches in a separate helper process on the first visible frame. It tries compatible hardware adapters first and can fall back to a software adapter such as Vulkan llvmpipe. Set `GALATEA_GPU=discrete` to require a discrete GPU, `GALATEA_GPU=cpu` to require software, or `GALATEA_GPU` to an adapter name or substring. The diagnostics overlay labels software FPS as **CPU**. If model loading or adapter initialization fails, the conversation remains usable and the client shows a notice.

If the viewport is too large for the adapter, the stage shows its backdrop and resumes rendering when the viewport fits. Kitty and Sixel use fitted cells for any frame whose image encoding exceeds the message budget.

For humanoid PMX rigs (using common Japanese bone and expression names), the renderer automatically infers anime material roles (`face`, `eye`, `hair`, `skin`, `cloth`, `metal`) and derives spring-based secondary motion from the model's PMX rigid bodies and joints.

## Idle, sleep, and expressions

Both characters start awake. Five minutes of inactivity put the 2D companion into its doze pose and ease the PMX avatar into sleep. Keyboard input, paste, clicks, drags, and scrolling wake the character. Open panels, the command palette, drafts with text or attachments, prompts, errors, and agent work keep it awake. The idle interval starts fresh when that activity ends. Terminal focus reports only affect desktop notifications.

The PMX avatar renders at up to 15 FPS during calm awake idle, including while a draft sits in the composer. Camera input, reactions, speech, agent work, and sleep or wake transitions use the active display cap. After the 2.4-second sleep transition, the avatar keeps its last pose and parks at 0 FPS. Changes to the viewport or stage appearance refresh the sleeping pose once. The character remains clickable and resumes rendering on wake.

Four minutes after live model activity ends in the observed Session, the character shows a quiet prompt-cache cue. The 2D companion uses the pack's sleepy face patch if available and keeps the pose's face otherwise. It shows a sweatdrop when emotes are enabled. The PMX avatar looks tired. The cue can appear while you type or browse a panel. It clears when you send the next message and expires at five minutes. The timing follows a local estimate of prompt-prefix reuse, displayed through the character alone.

Thinking, errors, and fatigue use a troubled expression in PMX. Tools and panels draw the gaze toward the workspace, and drafts draw it toward the composer. Streaming and questions use welcoming expressions. Context pressure increases fatigue. Substantial completions and successful compaction can trigger a nod while the character is awake.
- **Reactions**: Clicking the character's face wakes it with a 2.5-second nod, smile, and glance toward the click. Mouth motion reflects provisional assistant text (not reasoning or tool output) as a visual activity cue, with no audio.

## Interaction

Press `Alt+V` or click **Alt+V Hide UI** to enter viewing mode. The terminal keeps the draft, conversation, and covered panels while the stage owns input. Press `Esc` or `Alt+V`, or click **Esc show UI**, to restore the UI and prior focus. The stage consumes ordinary typing, paste, and composer and palette shortcuts.

A small viewport, missing asset, or renderer error leaves the hidden stage in place with its restore control and a notice. The PMX avatar fills supported viewports starting at 20 columns by 6 rows. Rendering pauses below that size while inactivity and cache timers keep counting. Occupied UI surfaces sit over frosted scrims, leaving the empty landing canvas at full brightness.

Both stages support diagnostics. Click a rendered 2D character cell to trigger a proud pose or wake the companion. With the UI visible, clicking empty stage space focuses the composer. The camera controls apply to PMX models.

| input | action |
|---|---|
| Left drag | Orbit camera (on empty landing canvas or with UI hidden) |
| Right drag or `Shift` + left drag | Pan camera |
| Mouse wheel | Zoom in or out |
| Click character head or body | Glance toward click and trigger a nod or wave |
| Double-click character | Reset camera |
| `Arrows` / `Shift+Arrows` (UI hidden) | Orbit / pan camera |
| `+` / `-` (UI hidden) | Zoom in or out |
| `Tab` or **Tab view** (UI hidden, PMX) | Cycle camera framing |
| `Tab` or **Tab next** (UI hidden, 2D) | Save the next healthy installed companion pack in sorted order, skipping `auto` and `off`. Shown when another healthy pack is available. |
| `r` / `R` or **r reset** (UI hidden) | Restore the default camera |
| `m` / `M` or **m display** (UI hidden) | Save the next companion display in the `chars`, `pixel`, `braille` cycle. The cycle skips `chars` after an atlas failure. PMX cycles through the same cell modes and then its preferred image protocol, when available or explicitly selected. Auto image selection is disabled over SSH/Mosh and in tmux/screen. |
| `c` / `C` or **c color** (UI hidden) | Save the other color setting, `color` or `mono`. |
| Search **Avatar: Display** (`/` or `Ctrl+P`) | Jump to **Display** in Config |
| Search **Avatar: Diagnostics** (`/` or `Ctrl+P`) | Toggle framing, action, expression, and frame-timing overlay |
| Search **Avatar: Reset camera** (`/` or `Ctrl+P`) | Restore default camera |

Display, color, and 2D character changes save to `tui.json` and update Config. The hint bar shows any save error. Narrow windows prioritize **Esc show UI** and fit complete controls beside it.

To export frame-timing statistics on exit, set `GALATEA_FRAME_METRICS` to an output file path before launching. (Timestamps measure up to terminal write completion, not monitor presentation.)
