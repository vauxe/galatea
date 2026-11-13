namespace Galatea.Protocol

open System.Text.Json
open System.Text.Json.Nodes
open Galatea.App.ResultWorkflow
open Galatea.Runtime

/// Shapes of the host notifications. Field names are the JSON member names.
/// A reply keeps its `items` as a `JsonElement`, because the reply decoders choose its shape by `view` or `operation`.
/// A diagnostics `data` object is free-form.
module NotificationWire =
    type Diagnostics =
        { kind: string
          id: string
          data: JsonElement option }

    type Quitting = { kind: string; id: string }

    type Host =
        { kind: string
          instance: string
          mode: string
          protocol_version: int64 option }

    type Accepted =
        { kind: string
          id: string
          session: string
          input: string
          sequence: int64 }

    type Control =
        { kind: string
          session: string
          input: string
          sequence: int64
          text: string }

    type Reply =
        { kind: string
          session: string
          call: string
          sequence: int64
          text: string
          turn: string option }

    type Delta =
        { kind: string
          session: string
          turn: string
          content_kind: string
          text: string }

    type Problem =
        { kind: string
          id: string option
          session: string option
          text: string }

    type HistoryLimit =
        { kind: string
          retained_bytes: int64 option }

    type History =
        { kind: string
          id: string
          view: string
          items: JsonElement option }

    type Workspace =
        { kind: string
          id: string
          operation: string
          items: JsonElement option }

    type Items =
        { kind: string
          id: string
          items: JsonElement option }

    type Rename = { session: string }

/// Client encoding and notification decoding for the shared HTTP protocol.
module ClientProtocol =
    let encode request =
        match request with
        | Request.Diagnostics(id, session, call) ->
            let root = JsonObject()
            JsonOut.text root "kind" "diagnostics"
            JsonOut.text root "id" id
            JsonOut.text root "session_id" session
            JsonOut.optText root "call_id" call
            root.ToJsonString()
        | Request.Answer(id, session, question, answer) ->
            JsonSerializer.Serialize
                {| kind = "answer"
                   id = id
                   session_id = session
                   question_id = question
                   text = answer |}
        | Request.QuitAgent id -> JsonSerializer.Serialize {| kind = "quit_agent"; id = id |}
        | Request.Workspace(id, request) -> (WorkspaceRequest.toJson id request).ToJsonString()
        | Request.Settings(id, request) -> (SettingsRequest.toJson id request).ToJsonString()
        | Request.ReadHistory(id, request) -> (HistoryRead.toJson id request).ToJsonString()
        | Request.Control(id, request) -> (ControlRequest.toJson id request).ToJsonString()
        | Request.Rename(id, request) ->
            JsonSerializer.Serialize
                {| kind = "rename"
                   id = id
                   session_id = request.session_id
                   title = request.title |}
        | Request.Sessions(id, query) -> (SessionsQuery.toJson id query).ToJsonString()
        | Request.Message message ->
            let root = JsonObject()
            JsonOut.text root "kind" "message"
            JsonOut.text root "id" message.id

            match message.target with
            | MessageTarget.Selector(selector, workdir, model, reasoningEffort) ->
                JsonOut.text root "session" selector
                JsonOut.optText root "workdir" workdir
                JsonOut.optText root "model" model
                JsonOut.optText root "reasoning_effort" reasoningEffort
            | MessageTarget.Session id -> JsonOut.text root "session_id" id

            JsonOut.text root "text" message.text
            root.Add("attachments", JsonSerializer.SerializeToNode message.attachments)
            root.Add("captures", JsonSerializer.SerializeToNode message.captures)
            JsonOut.flag root "context_only" message.context_only

            message.capture
            |> Option.iter (fun capture -> root.Add("capture", HostJson.serializeToNode capture))

            root.ToJsonString()

    let private correlationId (root: JsonElement) =
        match root.TryGetProperty "id" with
        | true, value when value.ValueKind = JsonValueKind.String -> Galatea.Runtime.StrictJson.text value
        | _ -> None

    /// A reply that answers a request reports its decoding failure as a `problem` for that request.
    let private correlated (decodeReply: JsonElement -> Result<Notification, string>) (root: JsonElement) =
        match decodeReply root, correlationId root with
        | Ok notification, _ -> Ok notification
        | Error text, Some id ->
            Ok(
                Notification.Problem
                    { id = Some id
                      session = None
                      text = text }
            )
        | Error text, None -> Error text

    let private host (root: JsonElement) =
        result {
            let! wire = StrictJson.decodeElement<NotificationWire.Host> root

            do!
                check
                    (wire.protocol_version = Some WireProtocol.version)
                    "$.protocol_version is not supported. Run matching host and client versions."

            let! instance = ReplyChecks.nonBlank "$" "instance" wire.instance

            let! mode =
                match wire.mode with
                | "standalone" -> Ok HostMode.Standalone
                | "shared" -> Ok HostMode.Shared
                | _ -> Error "$.mode must be one of: standalone, shared."

            return Notification.Host { instance = instance; mode = mode }
        }

    let private delta (root: JsonElement) =
        result {
            let! wire = StrictJson.decodeElement<NotificationWire.Delta> root

            let! reasoning =
                match wire.content_kind with
                | "text" -> Ok false
                | "reasoning" -> Ok true
                | _ -> Error "$.content_kind must be one of: text, reasoning."

            return Notification.Delta(wire.session, wire.turn, reasoning, wire.text)
        }

    let private history =
        correlated (fun root ->
            result {
                let! wire = StrictJson.decodeElement<NotificationWire.History> root
                let! items = wire.items |> ofOption "$.items is required"

                do!
                    check
                        (List.contains wire.view HistoryReply.views)
                        ("$.view must be one of: " + String.concat ", " HistoryReply.views)

                let! reply =
                    HistoryReply.decode wire.view items
                    |> Result.mapError (StrictJson.under "$.items")

                return Notification.History(wire.id, reply)
            })

    let private itemsReply decodeBody root =
        result {
            let! wire = StrictJson.decodeElement<NotificationWire.Items> root
            let! items = wire.items |> ofOption "$.items is required"
            return! decodeBody wire.id items
        }

    let private workspace =
        correlated (fun root ->
            result {
                let! wire = StrictJson.decodeElement<NotificationWire.Workspace> root
                let! operation = WorkspaceOperation.parse wire.operation
                let! items = wire.items |> ofOption "$.items is required"

                let! reply =
                    WorkspaceResponse.decode operation items
                    |> Result.mapError (StrictJson.under "$.items")

                return Notification.Workspace(wire.id, reply)
            })

    let private settings =
        correlated (
            itemsReply (fun id items ->
                if items.ValueKind = JsonValueKind.Object && fst (items.TryGetProperty "entries") then
                    CapabilityPage.decode items
                    |> Result.mapError (StrictJson.under "$.items")
                    |> Result.map (fun page -> Notification.Capabilities(id, page))
                else
                    SettingsSnapshot.decode items
                    |> Result.mapError (StrictJson.under "$.items")
                    |> Result.map (fun snapshot -> Notification.Settings(id, snapshot)))
        )

    let private renamed =
        correlated (
            itemsReply (fun id items ->
                ReplyChecks.wire<NotificationWire.Rename> "$.items" items
                |> Result.bind (fun r -> ReplyChecks.nonBlank "$.items" "session" r.session)
                |> Result.map (fun session -> Notification.Renamed(id, session)))
        )

    let private cases =
        [ "diagnostics",
          (fun root ->
              StrictJson.decodeElement<NotificationWire.Diagnostics> root
              |> Result.bind (fun w ->
                  w.data
                  |> ofOption "$.data is required"
                  |> Result.map (fun d -> Notification.Diagnostics(w.id, d))))
          "quitting",
          (fun root ->
              StrictJson.decodeElement<NotificationWire.Quitting> root
              |> Result.bind (fun w -> RequestChecks.identity "$.id" w.id)
              |> Result.map Notification.Quitting)
          "host", host
          "accepted",
          (fun root ->
              StrictJson.decodeElement<NotificationWire.Accepted> root
              |> Result.map (fun w -> Notification.Accepted(w.id, w.session, w.input, w.sequence)))
          "session", (fun root -> SessionSnapshot.decodeNotification root |> Result.map Notification.Session)
          "call",
          (fun root ->
              ReplyChecks.wire<SnapshotWire.Call> "$" root
              |> Result.bind (CallSnapshotDecoder.decode "$")
              |> Result.map Notification.Call)
          "control",
          (fun root ->
              StrictJson.decodeElement<NotificationWire.Control> root
              |> Result.map (fun w -> Notification.Control(w.session, w.input, w.sequence, w.text)))
          "reply",
          (fun root ->
              StrictJson.decodeElement<NotificationWire.Reply> root
              |> Result.map (fun w -> Notification.Reply(w.session, w.call, w.sequence, w.text, w.turn)))
          "delta", delta
          "problem",
          (fun root ->
              StrictJson.decodeElement<NotificationWire.Problem> root
              |> Result.map (fun w ->
                  Notification.Problem
                      { id = w.id
                        session = w.session
                        text = w.text }))
          "history_limit",
          (fun root ->
              StrictJson.decodeElement<NotificationWire.HistoryLimit> root
              |> Result.bind (fun w ->
                  check
                      (w.retained_bytes |> Option.forall (fun count -> count >= 0L))
                      "$.retained_bytes must be nonnegative."
                  |> Result.map (fun () -> Notification.HistoryLimit w.retained_bytes)))
          "history", history
          "sessions",
          correlated (
              itemsReply (fun id items ->
                  SessionPage.decode items
                  |> Result.mapError (StrictJson.under "$.items")
                  |> Result.map (fun page -> Notification.Sessions(id, page)))
          )
          "workspace", workspace
          "settings", settings
          "renamed", renamed ]

    /// Decodes one notification line. A reply to a request reports a malformed body as a `problem`.
    let decode maximumBytes (line: string) : Result<Notification, string> =
        match RequestChecks.utf8Length line with
        | None -> Error "Notification is not valid UTF-8 text."
        | Some length when length > maximumBytes -> Error "Notification exceeds its byte limit."
        | Some _ ->
            try
                use document = JsonDocument.Parse line
                StrictJson.decodeTaggedElement "kind" cases document.RootElement
            with :? JsonException as failure ->
                Error failure.Message
