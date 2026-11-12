namespace Galatea.Protocol

open System
open System.Text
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

    /// The sessions, settings, and renamed replies.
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
            root.Add("kind", JsonValue.Create "diagnostics")
            root.Add("id", JsonValue.Create id)
            root.Add("session_id", JsonValue.Create session)
            call |> Option.iter (fun call -> root.Add("call_id", JsonValue.Create call))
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
            root.Add("kind", JsonValue.Create "message")
            root.Add("id", JsonValue.Create message.id)

            let optional (name: string) (value: string option) =
                value |> Option.iter (fun value -> root.Add(name, JsonValue.Create value))

            match message.target with
            | MessageTarget.Selector(selector, workdir, model, reasoningEffort) ->
                root.Add("session", JsonValue.Create selector)
                optional "workdir" workdir
                optional "model" model
                optional "reasoning_effort" reasoningEffort
            | MessageTarget.Session id -> root.Add("session_id", JsonValue.Create id)

            root.Add("text", JsonValue.Create message.text)
            root.Add("attachments", JsonSerializer.SerializeToNode message.attachments)
            root.Add("captures", JsonSerializer.SerializeToNode message.captures)
            root.Add("context_only", JsonValue.Create message.context_only)

            message.capture
            |> Option.iter (fun capture -> root.Add("capture", JsonSerializer.SerializeToNode capture))

            root.ToJsonString()

    let private correlationId (root: JsonElement) =
        match root.TryGetProperty "id" with
        | true, value when value.ValueKind = JsonValueKind.String -> RequestChecks.tryText value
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

    let private diagnostics (root: JsonElement) =
        result {
            let! wire = StrictJson.decodeElement<NotificationWire.Diagnostics> root
            let! data = wire.data |> ofOption "$.data is required"
            return Notification.Diagnostics(wire.id, data)
        }

    let private quitting (root: JsonElement) =
        result {
            let! wire = StrictJson.decodeElement<NotificationWire.Quitting> root
            let! id = RequestChecks.identity "$.id" wire.id
            return Notification.Quitting id
        }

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

    let private accepted (root: JsonElement) =
        StrictJson.decodeElement<NotificationWire.Accepted> root
        |> Result.map (fun wire -> Notification.Accepted(wire.id, wire.session, wire.input, wire.sequence))

    let private control (root: JsonElement) =
        StrictJson.decodeElement<NotificationWire.Control> root
        |> Result.map (fun wire -> Notification.Control(wire.session, wire.input, wire.sequence, wire.text))

    let private reply (root: JsonElement) =
        StrictJson.decodeElement<NotificationWire.Reply> root
        |> Result.map (fun wire -> Notification.Reply(wire.session, wire.call, wire.sequence, wire.text, wire.turn))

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

    let private problem (root: JsonElement) =
        StrictJson.decodeElement<NotificationWire.Problem> root
        |> Result.map (fun wire ->
            Notification.Problem
                { id = wire.id
                  session = wire.session
                  text = wire.text })

    let private historyLimit (root: JsonElement) =
        result {
            let! wire = StrictJson.decodeElement<NotificationWire.HistoryLimit> root

            do!
                check
                    (wire.retained_bytes |> Option.forall (fun count -> count >= 0L))
                    "$.retained_bytes must be nonnegative."

            return Notification.HistoryLimit wire.retained_bytes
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

    let private sessions =
        correlated (fun root ->
            result {
                let! wire = StrictJson.decodeElement<NotificationWire.Items> root
                let! items = wire.items |> ofOption "$.items is required"
                let! page = SessionPage.decode items |> Result.mapError (StrictJson.under "$.items")
                return Notification.Sessions(wire.id, page)
            })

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

    let private isCapabilityPage (items: JsonElement) =
        items.ValueKind = JsonValueKind.Object && fst (items.TryGetProperty "entries")

    let private settings =
        correlated (fun root ->
            result {
                let! wire = StrictJson.decodeElement<NotificationWire.Items> root
                let! items = wire.items |> ofOption "$.items is required"

                if isCapabilityPage items then
                    let! page = CapabilityPage.decode items |> Result.mapError (StrictJson.under "$.items")
                    return Notification.Capabilities(wire.id, page)
                else
                    let! snapshot = SettingsSnapshot.decode items |> Result.mapError (StrictJson.under "$.items")
                    return Notification.Settings(wire.id, snapshot)
            })

    let private renamed =
        correlated (fun root ->
            result {
                let! wire = StrictJson.decodeElement<NotificationWire.Items> root
                let! items = wire.items |> ofOption "$.items is required"

                let! rename = ReplyChecks.wire<NotificationWire.Rename> "$.items" items

                let! session = ReplyChecks.nonBlank "$.items" "session" rename.session
                return Notification.Renamed(wire.id, session)
            })

    let private cases =
        [ "diagnostics", diagnostics
          "quitting", quitting
          "host", host
          "accepted", accepted
          "session", (fun root -> SessionSnapshot.decodeNotification root |> Result.map Notification.Session)
          "call",
          (fun root ->
              ReplyChecks.wire<SnapshotWire.Call> "$" root
              |> Result.bind (CallSnapshotDecoder.decode "$")
              |> Result.map Notification.Call)
          "control", control
          "reply", reply
          "delta", delta
          "problem", problem
          "history_limit", historyLimit
          "history", history
          "sessions", sessions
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
