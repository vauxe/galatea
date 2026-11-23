# Galatea.Terminal

Terminal provides the terminal host and interface components for
[Galatea.Tui](../Tui/README.md). It handles input, output, cell drawing,
layout, focus, text editing, and bounded output capture. These modules are compiled inside App.
They use no agent core types and define no client-protocol or conversation policy.

## Source map

| files | responsibility |
|---|---|
| [TextWidth.fs](TextWidth.fs) | Split text into grapheme clusters and measure their terminal columns. |
| [Style.fs](Style.fs), [CellBuffer.fs](CellBuffer.fs) | Represent styles (including `TextAttributes.Dim`) and hyperlinks, store styled cells and optional Kitty or Sixel `GraphicsPlacement` metadata, apply rectangular backdrop scrims via `CellBuffer.DimRect` and conventional modal dimming via `CellBuffer.Dim`, and clip drawing without splitting wide characters. |
| [FrameOutput.fs](FrameOutput.fs) | Compare frames and emit changed cells, colors, Kitty APC or Sixel DCS graphics placements and cleanup, and cursor position. |
| [Keys.fs](Keys.fs), [InputDecoder.fs](InputDecoder.fs) | Represent input events and decode fragmented keys, paste, pointer input, and terminal replies (including Kitty `a=q` graphics acknowledgments, DA1 Sixel attributes, and `CSI 16 t` cell pixel dimensions) |
| [TextEditor.fs](TextEditor.fs) | Edit immutable text with selection and undo. Move and delete at grapheme boundaries. |
| [UiElement.fs](UiElement.fs), [UiLayout.fs](UiLayout.fs) | Describe, arrange, and draw controls, scrolling regions, `Painter.PlaceGraphics`, `Ui.frostedScrim` surfaces, `Ui.scrimModal` overlays, and focus targets. |
| [UiMailbox.fs](UiMailbox.fs), [TerminalPresentation.fs](TerminalPresentation.fs), [TerminalWriter.fs](TerminalWriter.fs) | Bound admission, pair writes with displayed layouts, and serialize cancellable output. |
| [UiFocus.fs](UiFocus.fs), [UiDefaults.fs](UiDefaults.fs) | Resolve focus within modal scopes, navigate focus targets, and bind default widget input. |
| [UiApp.fs](UiApp.fs) | Own the run lifecycle, route input, and present frames. |
| [TerminalCapabilities.fs](TerminalCapabilities.fs) | Probe terminal capabilities, resolve output features, and save, enter, and restore terminal modes. |
| [TerminalDevice.fs](TerminalDevice.fs) | Provide Unix terminal and Windows console input and output devices. |
| [TerminalOutputCapture.fs](TerminalOutputCapture.fs) | Convert output into bounded readable text and report omitted or partial capture. |

```text
TUI view -> UiElement tree -> UiLayout -> CellBuffer + cursor
                                      |
                           FrameOutput compares frames
                                      |
                            terminal device output

terminal device input -> InputDecoder -> UiApp dispatch -> TUI handlers
```

`InputDecoder` consumes OSC and DCS strings and Kitty graphics APC replies (`ESC _ G … ST`); only recognized replies become events.
Escape followed by any other printable byte, including `_` and `^`, is that key with Alt; other APC and PM strings are not swallowed.
A lone Escape, `ESC [`, `ESC O`, and `ESC _` can also begin a sequence. After a 30-millisecond quiet period,
`UiApp` flushes them as Escape, Alt+[, Alt+O, and Alt+_, so the next key is not read as a sequence byte.

Start with `UiApp` for the event and frame lifecycle, or `TextEditor` for
editing. The caller owns immutable editor and interaction snapshots. Frame
preparation returns a replacement snapshot. Drawing reads that snapshot.
Tui's [UserShell](../Tui/UserShell.fs) launches local commands through the shared
[CommandProcess](../Common/CommandProcess.fs) and presents their output with
`TerminalOutputCapture`. Linux commands use the shared [process owner](../Common/OwnedProcess.fs)
for command lifetime and descendant cleanup.

The [client rendering contract](../Tui/README.md#rendering)
describes terminal behavior and its use in the client. [Implementation
status](../../../docs/status.md) records verification and limits. [Terminal
tests](../../../tests/Galatea.Terminal.Tests) cover text, input, layout, frame
replay, event handling, and process capture.
Shared virtual terminals and test devices live in [test support](../../../tests/TerminalSupport).
[Galatea.App.fsproj](../Galatea.App.fsproj) lists compilation order and
dependencies.
