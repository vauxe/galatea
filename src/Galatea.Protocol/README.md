# Galatea.Protocol

Protocol defines the JSON Lines messages shared by the backend in
[App](../Galatea.App/README.md) and the [terminal client](../Galatea.Tui/README.md).
It has no dependency on Core or Runtime; wire snapshots carry the information
clients need without exposing database records.

## Files and flow

| file | responsibility |
|---|---|
| [ClientContracts.fs](ClientContracts.fs) | Shared Session-query filters and retained conversation item types and codecs. |
| [Protocol.fs](Protocol.fs) | Request, notification, and snapshot types; server-side request decoding and notification encoding; bounded UTF-8 line reading. |
| [ClientProtocol.fs](ClientProtocol.fs) | Client-side request encoding and notification decoding. |

```text
Client Request → ClientProtocol.encode → JSON line → Protocol.decode → backend
Client Notification ← ClientProtocol.decode ← JSON line ← Protocol.encode ← backend
```

Start with `Request` and `Notification`, then follow their codecs.
`LineReader` handles stream framing; connection setup and request execution
belong to the callers. App validates the operation-specific control, history,
workspace, and settings request bodies.

When changing a wire message, update its types and both sides of the codec.
The exact fields and behavior belong to the
[client protocol](../../docs/client.md).
[Galatea.Protocol.fsproj](Galatea.Protocol.fsproj) lists compilation order and
project dependencies.
