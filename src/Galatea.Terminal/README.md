# Galatea.Terminal

Galatea.Terminal provides the terminal host and UI primitives used by
[Galatea.Tui](../Galatea.Tui/README.md). It owns terminal input and output,
cell-based drawing, layout, focus, and text editing. It depends on no other
Galatea project and knows nothing about the client protocol, Sessions, or
conversations. The [rendering contract](../../docs/client.md#rendering) defines
the client behavior built on these primitives.

## Components

| file | responsibility |
|---|---|
| [TextWidth.fs](TextWidth.fs) | Split text into grapheme clusters and measure their terminal columns. Layout, cursor placement, and output share this width rule. |
| [Style.fs](Style.fs) | Cell colors, text attributes, underline styles, and hyperlink targets. |
| [CellBuffer.fs](CellBuffer.fs) | Store a frame as a grid of styled cells; clip writes and keep wide characters whole. |
| [FrameOutput.fs](FrameOutput.fs) | Compare frames, reduce colors for the selected terminal depth, and emit changed cells and cursor position. |
| [Keys.fs](Keys.fs), [InputDecoder.fs](InputDecoder.fs) | Represent keys and decode terminal byte streams, including fragmented sequences, paste, pointer input, focus events, and capability replies. |
| [TextEditor.fs](TextEditor.fs) | Edit text with a cursor, selection, undo, and grapheme-aware movement and deletion. |
| [UiElement.fs](UiElement.fs), [UiLayout.fs](UiLayout.fs) | Describe and arrange controls, panels, scrolling regions, and focus targets; draw them into a cell buffer. |
| [UiApp.fs](UiApp.fs) | Run the event loop, query capabilities, refresh colors after supported theme notifications, render invalidated frames, and restore terminal modes. |
| [TerminalDevice.fs](TerminalDevice.fs) | Provide Unix terminal and Windows console devices for raw input and virtual-terminal output. |
| [CommandProcess.fs](CommandProcess.fs) | Start and stop owned noninteractive processes with EOF input and separate output pipes, without a controlling terminal. |
| [TerminalOutputCapture.fs](TerminalOutputCapture.fs) | Convert process output into bounded readable text and report omitted screen content or incomplete capture. |
| [VirtualTerminal.fs](VirtualTerminal.fs) | Provide an in-memory terminal for deterministic rendering and interaction tests. |

```text
TUI view -> UiElement tree -> UiLayout -> CellBuffer + cursor
                                      |
                           FrameOutput compares frames
                                      |
                            terminal device output

terminal device input -> InputDecoder -> UiApp event dispatch -> TUI handlers
```

## Rules

- Text written to a cell cannot send terminal control sequences. Control
  characters are shown as Unicode control pictures, and hyperlink targets
  containing controls are discarded.
- Layout and drawing use the same grapheme-width calculation. A wide character
  is never split at a frame edge, and output separates adjacent clusters that
  could otherwise combine on a grapheme-aware terminal.
- Unchanged frames produce no cell output. The cursor is hidden while a frame
  is drawn, then shown at the position returned by the view. Output color depth
  and optional terminal features come from the startup capability and
  environment information.
- The host can refresh its appearance from current preferences and capabilities
  without restarting terminal modes. A theme refresh invalidates the previous
  frame while preserving input, focus, and selection state.
- Editors and interface interaction state are immutable snapshots held by the
  client. Layout preparation returns a replacement interaction snapshot;
  drawing reads it without changing it.
- A control key identifies one logical interaction owner across redraws.
  Reusing a key for an unrelated control also reuses that identity. Pointer
  captures remain valid only while their owner is in the active modal scope;
  unkeyed controls retain a capture only while the same element instance exists.
  Intervening edits retire callbacks based on an older editor snapshot.
- `UiApp` queries original terminal modes before changing them and restores the
  reported values when it stops.
  Terminals without mode reports use private save/restore where available; see
  [status](../../docs/status.md#terminal-rendering) for the unsupported case.

[The tests](../../tests/Galatea.Terminal.Tests) exercise the editor, input
decoder, event loop, and frame output. Frame output is replayed through a strict
terminal model and compared with the expected cells, including seeded sequences
of frames with wide characters, emoji, styles, links, and resizes. Model-based
and PTY checks do not establish human visual acceptance in a real terminal.
