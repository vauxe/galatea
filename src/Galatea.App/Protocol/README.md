# Galatea.Protocol

Protocol defines the JSON messages shared by the backend in
[App](../README.md) and the [terminal client](../Tui/README.md).
Protocol is compiled inside App and uses no agent core domain or storage types.
Wire snapshots carry client data without exposing database records.

## Files and flow

| file | responsibility |
|---|---|
| [WireValue.fs](WireValue.fs) | Define `IWireValue` and the one JSON converter for protocol values written as their key. |
| [ClientValues.fs](ClientValues.fs) | Define protocol value types, their keys and parsing, and host JSON options. |
| [ClientContracts.fs](ClientContracts.fs) | Define typed controls, history reads, Session-query filters, retained conversation items, and their codecs. |
| [SessionSnapshots.fs](SessionSnapshots.fs) | Define Session snapshots and list pages; validate synchronization, ordering, and parent relationships. |
| [HistoryResponse.fs](HistoryResponse.fs) | Define history result variants, request matching, and codecs. |
| [CapabilityPage.fs](CapabilityPage.fs) | Define capability pages and validate entries, bindings, and pagination data. |
| [HistorySlices.fs](HistorySlices.fs) | Validate retained text and content responses and expose typed byte slices to clients. |
| [SettingsContracts.fs](SettingsContracts.fs) | Define settings requests, edits, snapshots, and capability-query arguments. |
| [WorkspaceContracts.fs](WorkspaceContracts.fs) | Define working-directory request targets, operation arguments, and capture provenance. |
| [WorkspaceResponse.fs](WorkspaceResponse.fs) | Define typed workspace results and validate their serialized fields. |
| [WorkspaceText.fs](WorkspaceText.fs) | Decode file previews and Git diffs with explicit byte ranges and source metadata. |
| [Protocol.fs](Protocol.fs) | Define shared request operations, response matching, notifications, and the injected client communication interface. Decode requests and encode notifications. Read bounded UTF-8 lines. |
| [ClientProtocol.fs](ClientProtocol.fs) | Encode client requests and decode notifications. |

```text
Client Request -> ClientProtocol.encode -> HTTP JSON -> Protocol.decode -> typed backend handler
Client Notification <- ClientProtocol.decode <- JSON line <- Protocol.encode <- backend
```

Start with `Request` and `Notification`, then follow their codecs.
`LineReader` separates incoming bytes into bounded UTF-8 lines.
Callers own connections and request execution. App validates domain preconditions after decoding typed requests.

When changing a wire message, update its types and both sides of the codec.
Exact fields and behavior belong to the [client protocol](../../../docs/client.md).
[Galatea.App.fsproj](../Galatea.App.fsproj) lists compilation order
and project dependencies.
