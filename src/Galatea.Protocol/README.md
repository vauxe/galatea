# Galatea.Protocol

Protocol defines the JSON messages shared by the backend in
[App](../Galatea.App/README.md) and the [terminal client](../Galatea.Tui/README.md).
It depends on neither Core nor Runtime. Wire snapshots carry client data
without exposing database records.

## Files and flow

| file | responsibility |
|---|---|
| [ClientContracts.fs](ClientContracts.fs) | Define typed controls, history reads, Session-query filters, retained conversation items, and their codecs. |
| [CapabilityPage.fs](CapabilityPage.fs) | Define capability pages and validate entries, bindings, and pagination data. |
| [HistorySlices.fs](HistorySlices.fs) | Validate retained text and content responses and expose typed byte slices to clients. |
| [WorkspaceResponse.fs](WorkspaceResponse.fs) | Validate directory, search, Git status, capture, and directory creation responses. |
| [WorkspaceText.fs](WorkspaceText.fs) | Decode file previews and Git diffs with explicit byte ranges and source metadata. |
| [Protocol.fs](Protocol.fs) | Define shared request operations, response matching, notifications, snapshots, and the injected client communication interface. Decode requests and encode notifications. Read bounded UTF-8 lines. |
| [ClientProtocol.fs](ClientProtocol.fs) | Encode client requests and decode notifications. |

```text
Client Request -> ClientProtocol.encode -> HTTP JSON -> Protocol.decode -> typed backend handler
Client Notification <- ClientProtocol.decode <- JSON line <- Protocol.encode <- backend
```

Start with `Request` and `Notification`, then follow their codecs.
`LineReader` separates incoming bytes into bounded UTF-8 lines.
Callers own connections and request execution. App validates domain preconditions and the remaining JSON request bodies.

When changing a wire message, update its types and both sides of the codec.
Exact fields and behavior belong to the [client protocol](../../docs/client.md).
[Galatea.Protocol.fsproj](Galatea.Protocol.fsproj) lists compilation order
and project dependencies.
