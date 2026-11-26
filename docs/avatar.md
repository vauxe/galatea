# Terminal avatar

The optional terminal avatar renders a local 3D PMX character behind Galatea's terminal interface. It is purely visual: it shares the active terminal client, never sends model requests, and is disabled by default.

For rendering internals, material profiles, secondary motion schemas, native build requirements, and diagnostic captures, see [Avatar architecture](avatar-architecture.md). See [Implementation status](status.md#terminal-rendering-and-avatar) for GPU and terminal qualification limits.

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
- **Session activity**: Thinking uses a shy expression. Tools shift the character's gaze, and streaming or a waiting question holds a smile.
- **Reactions**: Clicking the character's face wakes it with a 2.5-second nod, smile, and glance toward the click. Mouth motion reflects provisional assistant text (not reasoning or tool output) as a visual activity cue, with no audio or lip sync.

## Interaction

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
