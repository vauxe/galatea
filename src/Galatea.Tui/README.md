# Galatea.Tui

Tui implements the Hex1b terminal client. It depends on
[Protocol](../Galatea.Protocol/README.md) and communicates with the shared
backend through JSON Lines. Runtime owns task execution; this project owns
client display state and interaction.

## Files and flow

| file | responsibility |
|---|---|
| [ClientState.fs](ClientState.fs) | Client state, events, and effects; pure updates for submitted commands, notifications, and disconnection. |
| [Connection.fs](Connection.fs) | Connect to the local socket, start a backend candidate using launch information supplied by App when needed, perform the readiness handshake, and send/receive bounded messages. |
| [TerminalClient.fs](TerminalClient.fs) | Build the Hex1b view, manage editors and drafts, process events serially, and execute effects. Also provides the single-request client helper. |
| [InlineTerminal.fs](InlineTerminal.fs) | Adapt terminal output so completed text enters scrollback while the live input and status area can redraw. |

```text
User submission / backend notification
                  ↓
          ClientState.update
                  ↓
        updated state + effects
                  ↓
 TerminalClient renders and handles effects
        ↙                         ↘
 Connection sends requests     InlineTerminal prints output
```

Read `ClientState.update` first, then `TerminalClient.runWith` to see how state
and effects connect to Hex1b. Editor state stays in `TerminalClient` so cursor,
selection, and undo history survive redraws. App supplies the backend launch
command; the client connection does not own the backend's admitted work.

Interaction and wire contracts belong to
[Client protocol and terminal client](../../docs/client.md).
[Galatea.Tui.fsproj](Galatea.Tui.fsproj) lists compilation order and dependencies.
