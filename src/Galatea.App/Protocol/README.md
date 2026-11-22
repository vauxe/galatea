# Galatea.Protocol

Protocol defines the JSON messages shared by the backend in
[App](../README.md) and the [terminal client](../Tui/README.md).
Protocol is compiled inside App and uses no agent core domain or storage types.
Wire snapshots carry client data without exposing database records.

## Files and flow

| file | responsibility |
|---|---|
| [WireValue.fs](../Common/WireValue.fs) | Define `IWireValue` and the one JSON converter for protocol values written as their key. |
| [ClientValues.fs](ClientValues.fs) | Define protocol value types, their keys and parsing, and host JSON options. |
| [ClientContracts.fs](ClientContracts.fs) | Define typed controls, history reads, Session-query filters, and their request codecs. |
| [SessionSnapshots.fs](SessionSnapshots.fs) | Define Session snapshots and list pages. |
| [HistoryResponse.fs](HistoryResponse.fs) | Define history result variants, retained text slices, and view matching. |
| [CapabilityPage.fs](CapabilityPage.fs) | Define capability pages and entries. |
| [ConversationRecords.fs](ConversationRecords.fs) | Define stored messages, sources, parts, and task states. |
| [SettingsContracts.fs](SettingsContracts.fs) | Define settings requests, edits, snapshots, and capability-query arguments. |
| [Protocol.fs](Protocol.fs) | Define shared request operations, response matching, notifications, and the injected client communication interface. Decode requests and encode notifications. |
| [ClientProtocol.fs](ClientProtocol.fs) | Encode client requests and decode notifications. |

```text
Client Request -> ClientProtocol.encode -> HTTP JSON -> Protocol.decode -> typed backend handler
Client Notification <- ClientProtocol.decode <- JSON line <- Protocol.encode <- backend
```

Start with `Request` and `Notification`, then follow their codecs.
Callers use [`BoundedLineReader`](../Common/BoundedIO.fs) to split incoming bytes into bounded UTF-8 lines.
Callers own connections and request execution. App validates domain preconditions after decoding typed requests.

Host JSON encodes and decodes the same notification types. Request codecs validate client input before passing it to the backend.
Exact fields and behavior belong to the [client protocol](../../../docs/client.md).
[Galatea.App.fsproj](../Galatea.App.fsproj) lists compilation order
and project dependencies.
