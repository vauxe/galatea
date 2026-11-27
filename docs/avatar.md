# Terminal avatar

Galatea can render an optional character behind the terminal interface. Install a zero-GPU 2D companion pack or configure a local 3D PMX model. Both use the same stage director and never send model requests. Without an installed pack or configured model, the terminal keeps its native background and typographic landing canvas.

For rendering internals, material profiles, secondary motion schemas, native build requirements, and diagnostic captures, see [Avatar architecture](avatar-architecture.md). See [Implementation status](status.md#terminal-rendering-and-avatar) for GPU and terminal qualification limits.

## Use a 2D companion

Place each pack in `<GALATEA_HOME>/companions/<id>/`, normally `~/.galatea/companions/<id>/` beside `tui.json`. The client only discovers this explicit preferences directory. It does not search the working directory. Restart, reload Config, or save a Companion choice to rediscover installed packs.

Run `/config` and open the **Client** section:

- **Companion** cycles through `auto`, installed pack IDs in sorted order, and `off`.
- **Companion display** cycles through `auto`, `chars`, `braille`, `kitty`, and `sixel`.
- **Companion emotes** toggles sweatdrops, sparkles, and sleep cues.

Choices save atomically and apply live. Existing preferences without `companion`, or with `companion: null`, use these defaults. Saves omit the object when all values are defaults.

```json
{
  "companion": {
    "mode": "auto",
    "display": "auto",
    "emotes": true
  }
}
```

`auto` matches the active model, then provider, against each pack's case-insensitive `model_match` substrings. In a Channel, a streaming member takes priority over a running or waiting member with a known Session binding. Otherwise the active conversation supplies the model and provider. The fallback is the installed `deepseek` pack, then the first installed pack. `off` or an unresolved explicit ID leaves the native canvas visible.

Companions yield completely below 64 columns or 12 rows. They pause immediately when the terminal loses focus or animation is paused. A configured PMX model always takes precedence over 2D packs. Clear **Avatar model** to return to the companion. If a discovered PNG becomes unreadable, the client disables that pack revision, shows one notice, and restores the native canvas. Reloading the same revision does not retry it.

### Pack format

A pack contains `pack.json`, a license file, transparent RGBA PNG pose bases, and optional inner-face patches and emote overlays. Paths are relative to the pack root. This minimal pack uses one pose for missing variants:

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

- **In the terminal client**: Run `/avatar` (or pick `avatar` in `Ctrl+P`) to open **Avatar · Model** in Config, then press `Enter` to pick an absolute `.pmx` 2.0 file. Once a model is set, **Display** appears in the same group. Changes validate, save atomically to `tui.json`, and apply live. Use **Clear** in the Model picker to disable the avatar.
- **In `tui.json`**:

```json
{
  "avatar": {
    "model": "/absolute/path/character/model.pmx",
    "display": "auto"
  }
}
```

| field | meaning |
|---|---|
| `model` | Required absolute path to a `.pmx` 2.0 model file |
| `display` | Optional output mode: `auto` (default, selects Kitty PNG -> Sixel -> Chars from terminal capabilities), `kitty`, `sixel`, `chars`, or `braille` |

Saves omit `display` when set to `auto`. Unknown, duplicate, or legacy avatar fields (such as `motion` or `layout`) fail validation. Restart the client only when editing `tui.json` externally.

The renderer launches in a separate helper process on the first visible frame without blocking chat input. If the model is missing or GPU initialization fails, Galatea reports a notice and keeps the conversation usable.

For humanoid PMX rigs (using common Japanese bone and expression names), the renderer automatically infers anime material roles (`face`, `eye`, `hair`, `skin`, `cloth`, `metal`) and derives spring-based secondary motion from the model's PMX rigid bodies and joints.

## Idle, sleep, and expressions

- **Startup presence**: Starts asleep when the chat and UI are idle; starts awake if there is a draft, an open panel or palette, or active/waiting agent work.
- **Sleep and wake**: After 30 seconds of inactivity on the animation clock, the character eases into sleep (planted feet, bowed head, closed eyes). Keyboard input, typing, paste, clicks, drags, and scrolling wake it smoothly; passive mouse movement leaves it asleep.
- **Session activity**: Thinking, errors, and fatigue use a troubled expression without blush. Tools and panels draw the gaze toward the workspace. Typing draws it toward the composer. Streaming and questions use welcoming expressions. Context pressure continuously increases fatigue. Substantial completions and successful compaction trigger a nod. Losing window focus puts the character to sleep.
- **Reactions**: Clicking the character's face wakes it with a 2.5-second nod, smile, and glance toward the click. Mouth motion reflects provisional assistant text (not reasoning or tool output) as a visual activity cue, with no audio.

## Interaction

Both character views support `Alt+V` to hide or restore the UI and `Shift+M` to cycle display modes while hidden. Clicking an opaque 2D character cell triggers a cheerful proud bounce or wakes it from sleep. Transparent background cells do not trigger a poke. Companions support pause and diagnostics through the shared avatar controls. Camera controls below apply to 3D PMX models.

The avatar fills the terminal whenever a model is configured and the window is at least 20 columns by 8 rows. Messages, drawers, and the bottom bar sit over dark frosted scrims so text remains readable while the empty landing canvas stays full brightness.

Press `Alt+V` to hide the UI and inspect the character while keeping your draft and conversation alive. Press `Esc`, `Alt+V`, or `Enter`—or start typing or pasting—to restore the UI.

| input | action |
|---|---|
| Left drag | Orbit camera (on empty landing canvas or with UI hidden) |
| Right drag or `Shift` + left drag | Pan camera |
| Mouse wheel | Zoom in or out |
| Click character head or body | Glance toward click and trigger a nod or wave |
| Double-click character | Reset camera |
| `Arrows` / `Shift+Arrows` (UI hidden) | Orbit / pan camera |
| `+` / `-` (UI hidden) | Zoom in or out |
| `Tab` (UI hidden) | Cycle camera framing |
| `Space` (UI hidden) | Pause or resume animation |
| `Shift+M` (UI hidden) | Cycle Chars, Braille, and graphics mode (uses Sixel if reported, otherwise Kitty) |
| Search **Avatar: Display** (`/` or `Ctrl+P`) | Jump to **Display** in Config |
| Search **Avatar: Diagnostics** (`/` or `Ctrl+P`) | Toggle framing, action, expression, and frame-timing overlay |
| Search **Avatar: Reset camera** (`/` or `Ctrl+P`) | Restore default camera |

To export frame-timing statistics on exit, set `GALATEA_FRAME_METRICS` to an output file path before launching. (Timestamps measure up to terminal write completion, not monitor presentation.)
