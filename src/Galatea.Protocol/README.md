# Galatea.Protocol

Protocol defines the JSON messages shared by the backend in
[App](../Galatea.App/README.md) and the [terminal client](../Galatea.Tui/README.md).
It depends on neither Core nor Runtime. Wire snapshots carry client data
without exposing database records.

## Files and flow

| file | responsibility |
|---|---|
| [ClientContracts.fs](ClientContracts.fs) | Define shared Session-query filters and retained conversation item types and codecs. |
| [Protocol.fs](Protocol.fs) | Define requests, notifications, snapshots, and the injected client communication interface. Decode requests and encode notifications. Read bounded UTF-8 lines. |
| [ClientProtocol.fs](ClientProtocol.fs) | Encode client requests and decode notifications. |

```text
Client Request -> ClientProtocol.encode -> JSON line -> Protocol.decode -> backend
Client Notification <- ClientProtocol.decode <- JSON line <- Protocol.encode <- backend
```

Start with `Request` and `Notification`, then follow their codecs.
`LineReader` separates incoming bytes into bounded UTF-8 lines.
Callers own connections and request execution. App validates operation-specific control, history, workspace,
and settings request bodies.

When changing a wire message, update its types and both sides of the codec.
Exact fields and behavior belong to the [client protocol](../../docs/client.md).
[Galatea.Protocol.fsproj](Galatea.Protocol.fsproj) lists compilation order
and project dependencies.
