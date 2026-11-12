namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes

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

    let decode maximumBytes (line: string) =
        try
            if UTF8Encoding(false, true).GetByteCount line > maximumBytes then
                invalidOp "Notification exceeds its byte limit."

            use document = JsonDocument.Parse line
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                invalidOp "A notification must be an object."

            let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if (Set.ofList names).Count <> names.Length then
                invalidOp "Duplicate notification property."

            let text = WireJson.text root
            let optional = WireJson.optionalText root

            let sequence () = root.GetProperty("sequence").GetInt64()
            let session () = text "session"

            match text "kind" with
            | "diagnostics" ->
                WireJson.fields "diagnostics" (set [ "kind"; "id"; "data" ]) root
                Notification.Diagnostics(text "id", (root.GetProperty "data").Clone())
            | "quitting" ->
                WireJson.fields "quitting" (set [ "kind"; "id" ]) root
                let id = text "id"

                if String.IsNullOrWhiteSpace id || Encoding.UTF8.GetByteCount id > 256 then
                    invalidOp "Quit response identity is invalid."

                Notification.Quitting id
            | "host" ->
                WireJson.fields "host" (set [ "kind"; "instance"; "mode"; "protocol_version" ]) root

                if WireJson.optionalInt64 root "protocol_version" <> Some WireProtocol.version then
                    invalidOp "Unsupported client protocol. Run matching host and client versions."

                let instance = text "instance"

                if String.IsNullOrWhiteSpace instance then
                    invalidOp "Host instance must not be empty."

                let mode =
                    match text "mode" with
                    | "standalone" -> HostMode.Standalone
                    | "shared" -> HostMode.Shared
                    | _ -> invalidOp "Unknown host launch mode."

                Notification.Host { instance = instance; mode = mode }
            | "accepted" -> Notification.Accepted(text "id", session (), text "input", sequence ())
            | "session" ->
                SessionSnapshot.decode root
                |> Result.defaultWith invalidOp
                |> Notification.Session
            | "call" -> Notification.Call(root.Deserialize<CallSnapshot>() |> Option.ofObj |> Option.get)
            | "control" -> Notification.Control(session (), text "input", sequence (), text "text")
            | "reply" -> Notification.Reply(session (), text "call", sequence (), text "text", optional "turn")
            | "delta" ->
                let kind = text "content_kind"

                if kind <> "text" && kind <> "reasoning" then
                    invalidOp "Unknown delta content kind."

                Notification.Delta(session (), text "turn", (kind = "reasoning"), text "text")
            | "problem" ->
                Notification.Problem
                    { id = optional "id"
                      session = optional "session"
                      text = text "text" }
            | "history_limit" ->
                let value = root.GetProperty "retained_bytes"

                if value.ValueKind = JsonValueKind.Null then
                    Notification.HistoryLimit None
                else
                    let count = value.GetInt64()

                    if count < 0L then
                        invalidOp "retained_bytes must be nonnegative."

                    Notification.HistoryLimit(Some count)
            | "history" ->
                let id = text "id"

                let decoded =
                    try
                        HistoryReply.decode (optional "view" |> Option.defaultValue "") (root.GetProperty "items")
                    with
                    | :? InvalidOperationException as error -> Error error.Message
                    | :? Collections.Generic.KeyNotFoundException -> Error "A history response property is missing."

                match decoded with
                | Ok reply -> Notification.History(id, reply)
                | Error error ->
                    Notification.Problem
                        { id = Some id
                          session = None
                          text = error }
            | "sessions" ->
                let id = text "id"

                let decoded =
                    try
                        SessionPage.decode (root.GetProperty "items")
                    with :? Collections.Generic.KeyNotFoundException ->
                        Error "A Session page property is missing."

                match decoded with
                | Ok page -> Notification.Sessions(id, page)
                | Error error ->
                    Notification.Problem
                        { id = Some id
                          session = None
                          text = error }
            | "workspace" ->
                let id = text "id"

                let decoded =
                    try
                        let operation = text "operation" |> WorkspaceOperation.parse
                        WorkspaceResponse.decode operation (root.GetProperty "items")
                    with
                    | :? InvalidOperationException as error -> Error error.Message
                    | :? Collections.Generic.KeyNotFoundException -> Error "A workspace response property is missing."

                match decoded with
                | Ok reply -> Notification.Workspace(id, reply)
                | Error error ->
                    Notification.Problem
                        { id = Some id
                          session = None
                          text = error }
            | "settings" ->
                let id = text "id"

                let decoded =
                    try
                        let items = root.GetProperty "items"

                        if items.TryGetProperty("entries") |> fst then
                            CapabilityPage.decode items
                            |> Result.map (fun page -> Notification.Capabilities(id, page))
                        else
                            SettingsSnapshot.decode items
                            |> Result.map (fun snapshot -> Notification.Settings(id, snapshot))
                    with failure ->
                        Error failure.Message

                match decoded with
                | Ok reply -> reply
                | Error error ->
                    Notification.Problem
                        { id = Some id
                          session = None
                          text = error }
            | "renamed" ->
                let id = text "id"

                try
                    let items = root.GetProperty "items"
                    WireJson.fields "rename response" (set [ "session" ]) items
                    let session = WireJson.text items "session"

                    if String.IsNullOrWhiteSpace session then
                        invalidOp "Rename response Session is missing."

                    Notification.Renamed(id, session)
                with failure ->
                    Notification.Problem
                        { id = Some id
                          session = None
                          text = failure.Message }
            | _ -> invalidOp "Unknown notification kind."
            |> Ok
        with
        | :? JsonException as error -> Error error.Message
        | :? InvalidOperationException as error -> Error error.Message
        | :? Collections.Generic.KeyNotFoundException -> Error "A notification property is missing."
        | :? EncoderFallbackException -> Error "Notification is not valid UTF-8 text."
        | :? FormatException -> Error "Invalid notification number."
