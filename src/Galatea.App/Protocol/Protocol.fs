namespace Galatea.Protocol

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

module ClientLimits =
    /// Maximum UTF-8 bytes in one message's inline text, including context-only messages.
    let maxMessageUtf8Bytes = 65_536L

    let maxObjectUtf8Bytes = 1_048_576

/// Where a message goes. A selector names a root Session; a new Session needs `workdir`
/// and can choose its model. An existing Session is addressed by its ID alone.
[<RequireQualifiedAccess>]
type MessageTarget =
    | Selector of selector: string * workdir: string option * model: string option * reasoningEffort: string option
    | Session of id: string

type Message =
    { id: string
      target: MessageTarget
      text: string
      attachments: string list
      captures: string list
      context_only: bool
      capture: JsonElement option }

module Message =
    let selector message =
        match message.target with
        | MessageTarget.Selector(selector, _, _, _) -> Some selector
        | MessageTarget.Session _ -> None

    let sessionId message =
        match message.target with
        | MessageTarget.Session id -> Some id
        | MessageTarget.Selector _ -> None

    let workdir message =
        match message.target with
        | MessageTarget.Selector(_, workdir, _, _) -> workdir
        | MessageTarget.Session _ -> None

    let model message =
        match message.target with
        | MessageTarget.Selector(_, _, model, _) -> model
        | MessageTarget.Session _ -> None

    let reasoningEffort message =
        match message.target with
        | MessageTarget.Selector(_, _, _, effort) -> effort
        | MessageTarget.Session _ -> None

/// The decoded operation is shared by clients and backend handlers.
[<RequireQualifiedAccess>]
type RequestOperation =
    | Workspace of WorkspaceOperation
    | Settings of SettingsOperation
    | History

module RequestOperation =
    let wire operation =
        match operation with
        | RequestOperation.Workspace WorkspaceOperation.List -> "workspace", Some "operation", "list"
        | RequestOperation.Workspace WorkspaceOperation.Search -> "workspace", Some "operation", "search"
        | RequestOperation.Workspace WorkspaceOperation.Preview -> "workspace", Some "operation", "preview"
        | RequestOperation.Workspace WorkspaceOperation.GitStatus -> "workspace", Some "operation", "git_status"
        | RequestOperation.Workspace WorkspaceOperation.GitDiff -> "workspace", Some "operation", "git_diff"
        | RequestOperation.Workspace WorkspaceOperation.Mkdir -> "workspace", Some "operation", "mkdir"
        | RequestOperation.Workspace WorkspaceOperation.Capture -> "workspace", Some "operation", "capture"
        | RequestOperation.Settings SettingsOperation.Get -> "settings", Some "operation", "get"
        | RequestOperation.Settings SettingsOperation.SetDefaults -> "settings", Some "operation", "set_defaults"
        | RequestOperation.Settings SettingsOperation.Capabilities -> "settings", Some "operation", "capabilities"
        | RequestOperation.History -> "history", None, "history"

    let parse kind name =
        match kind, name with
        | "workspace", "list" -> RequestOperation.Workspace WorkspaceOperation.List
        | "workspace", "search" -> RequestOperation.Workspace WorkspaceOperation.Search
        | "workspace", "preview" -> RequestOperation.Workspace WorkspaceOperation.Preview
        | "workspace", "git_status" -> RequestOperation.Workspace WorkspaceOperation.GitStatus
        | "workspace", "git_diff" -> RequestOperation.Workspace WorkspaceOperation.GitDiff
        | "workspace", "mkdir" -> RequestOperation.Workspace WorkspaceOperation.Mkdir
        | "workspace", "capture" -> RequestOperation.Workspace WorkspaceOperation.Capture
        | "settings", "get" -> RequestOperation.Settings SettingsOperation.Get
        | "settings", "set_defaults" -> RequestOperation.Settings SettingsOperation.SetDefaults
        | "settings", "capabilities" -> RequestOperation.Settings SettingsOperation.Capabilities
        | "history", _ -> RequestOperation.History
        | _ -> invalidOp "Unknown request operation."

type RenameRequest = { session_id: string; title: string }

[<RequireQualifiedAccess>]
type Request =
    | Message of Message
    | Sessions of id: string * query: SessionsQuery
    | Rename of id: string * request: RenameRequest
    | Control of id: string * request: ControlRequest
    | ReadHistory of id: string * request: HistoryRead
    | Settings of id: string * request: SettingsRequest
    | Workspace of id: string * request: WorkspaceRequest
    | QuitAgent of id: string

module Request =
    let id =
        function
        | Request.Message message -> message.id
        | Request.Sessions(id, _)
        | Request.Rename(id, _)
        | Request.Control(id, _)
        | Request.ReadHistory(id, _)
        | Request.Workspace(id, _)
        | Request.Settings(id, _)
        | Request.QuitAgent id -> id

    let operationName request =
        let _, _, name = RequestOperation.wire request
        name

    let isSettings =
        function
        | RequestOperation.Settings _ -> true
        | _ -> false

    let create id request fields =
        let root = JsonObject()

        for name, value: JsonElement in fields do
            if List.contains name [ "kind"; "id"; "operation"; "control" ] then
                invalidArg "fields" "Request headers and operation are supplied separately."

            root.Add(name, JsonNode.Parse(value.GetRawText()))

        let payload = JsonSerializer.SerializeToElement root

        match request with
        | RequestOperation.Settings operation -> Request.Settings(id, SettingsRequest.ofJson operation payload)
        | RequestOperation.Workspace operation -> Request.Workspace(id, WorkspaceRequest.ofJson operation payload)
        | RequestOperation.History -> Request.ReadHistory(id, HistoryRead.ofJson payload)

    let responseKind =
        function
        | Request.Control _
        | Request.Message _ -> "accepted"
        | Request.ReadHistory _ -> "history"
        | Request.Settings _ -> "settings"
        | Request.Workspace _ -> "workspace"
        | Request.Sessions _ -> "sessions"
        | Request.Rename _ -> "renamed"
        | Request.QuitAgent _ -> "quitting"

type ProtocolProblem =
    { id: string option
      session: string option
      text: string }

[<RequireQualifiedAccess>]
type Notification =
    | History of id: string * reply: HistoryReply
    | Workspace of id: string * reply: WorkspaceReply
    | Settings of id: string * snapshot: SettingsSnapshot
    | Host of HostSnapshot
    | Accepted of id: string * session: string * input: string * sequence: int64
    | Session of SessionSnapshot
    | Call of CallSnapshot
    | Control of session: string * input: string * sequence: int64 * text: string
    | Reply of session: string * call: string * sequence: int64 * text: string * turn: string option

    | Delta of session: string * turn: string * reasoning: bool * text: string
    | Problem of ProtocolProblem
    | Quitting of id: string
    | HistoryLimit of retainedBytes: int64 option
    | Sessions of id: string * page: SessionPage
    | Capabilities of id: string * page: CapabilityPage
    | Renamed of id: string * session: string

module Response =
    let key =
        function
        | Notification.History(id, _) -> Some(id, Some "history")
        | Notification.Accepted(id, _, _, _) -> Some(id, Some "accepted")
        | Notification.Settings(id, _) -> Some(id, Some "settings")
        | Notification.Workspace(id, _) -> Some(id, Some "workspace")
        | Notification.Sessions(id, _) -> Some(id, Some "sessions")
        | Notification.Capabilities(id, _) -> Some(id, Some "settings")
        | Notification.Renamed(id, _) -> Some(id, Some "renamed")
        | Notification.Quitting id -> Some(id, Some "quitting")
        | Notification.Problem { id = Some id } -> Some(id, None)
        | _ -> None

    let matches request notification =
        match key notification with
        | Some(id, kind) ->
            let settingsMatch =
                match request, notification with
                | Request.Settings _, Notification.Problem _ -> true
                | Request.Settings(_, SettingsRequest.Capabilities _), Notification.Capabilities _ -> true
                | Request.Settings(_, (SettingsRequest.Get _ | SettingsRequest.SetDefaults _)), Notification.Settings _ ->
                    true
                | Request.Settings _, _
                | _, Notification.Settings _ -> false
                | _ -> true

            let workspaceMatch =
                match request, notification with
                | Request.Workspace _, Notification.Problem _ -> true
                | Request.Workspace(_, request), Notification.Workspace(_, reply) ->
                    WorkspaceAction.operation request.action = WorkspaceReply.operation reply
                | Request.Workspace _, _
                | _, Notification.Workspace _ -> false
                | _ -> true

            let historyMatch =
                match request, notification with
                | Request.ReadHistory(_, request), Notification.History(_, reply) ->
                    HistoryReply.matches request.view reply
                | Request.ReadHistory _, Notification.Problem _ -> true
                | Request.ReadHistory _, _
                | _, Notification.History _ -> false
                | _ -> true

            let renameMatch =
                match request, notification with
                | Request.Rename(_, request), Notification.Renamed(_, session) -> request.session_id = session
                | _ -> true

            id = Request.id request
            && (kind.IsNone || kind = Some(Request.responseKind request))
            && settingsMatch
            && workspaceMatch
            && historyMatch
            && renameMatch
        | None -> false

type IClientConnection =
    abstract Read: CancellationToken -> Task<Result<Notification, string> option>
    abstract Send: Request * CancellationToken -> Task<Result<unit, ProtocolProblem>>
    abstract Reconnect: CancellationToken -> Task<IClientConnection>
    abstract Close: unit -> Task

module Protocol =
    let private strictUtf8 = UTF8Encoding(false, true)

    let private requiredString = WireJson.text

    let private identity root name =
        let value = requiredString root name

        if String.IsNullOrWhiteSpace value || strictUtf8.GetByteCount value > 256 then
            invalidOp (name + " must be nonempty and at most 256 UTF-8 bytes.")

        value

    let private optionalString = WireJson.optionalText

    let decode maximumBytes line =
        let mutable requestId = None

        try
            if strictUtf8.GetByteCount(line: string) > maximumBytes then
                invalidOp "Input line exceeds its byte limit."

            use document = JsonDocument.Parse line
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                invalidOp "A JSON object is required."

            let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

            if (Set.ofList names).Count <> names.Length then
                invalidOp "Duplicate JSON property."

            let id = identity root "id"
            requestId <- Some id

            match requiredString root "kind" with
            | "quit_agent" ->
                WireJson.fields "quit_agent" (set [ "kind"; "id" ]) root
                Ok(Request.QuitAgent id)
            | "message" ->
                if
                    names
                    |> List.exists (fun name ->
                        not (
                            Set.contains
                                name
                                (set
                                    [ "kind"
                                      "id"
                                      "session"
                                      "session_id"
                                      "text"
                                      "workdir"
                                      "attachments"
                                      "captures"
                                      "model"
                                      "reasoning_effort"
                                      "context_only"
                                      "capture" ])
                        ))
                then
                    invalidOp "Unknown message field."

                let stringList (field: string) =
                    match root.TryGetProperty field with
                    | false, _ -> []
                    | true, value when value.ValueKind = JsonValueKind.Array ->
                        value.EnumerateArray()
                        |> Seq.map (fun value ->
                            if value.ValueKind <> JsonValueKind.String then
                                invalidOp (field + " entries must be text.")

                            value.GetString()
                            |> Option.ofObj
                            |> Option.defaultWith (fun () -> invalidOp ("Invalid " + field + " entry.")))
                        |> Seq.toList
                    | _ -> invalidOp (field + " must be an array.")

                let target name =
                    optionalString root name
                    |> Option.map (fun value ->
                        if String.IsNullOrWhiteSpace value || strictUtf8.GetByteCount value > 256 then
                            invalidOp (name + " must be nonempty and at most 256 UTF-8 bytes.")

                        value)

                let selector = target "session"
                let sessionId = target "session_id"

                let contextOnly =
                    match root.TryGetProperty "context_only" with
                    | false, _ -> false
                    | true, value when value.ValueKind = JsonValueKind.True -> true
                    | true, value when value.ValueKind = JsonValueKind.False -> false
                    | _ -> invalidOp "context_only must be a boolean."

                let capture =
                    match root.TryGetProperty "capture" with
                    | false, _ -> None
                    | true, value when value.ValueKind = JsonValueKind.Object ->
                        if strictUtf8.GetByteCount(value.GetRawText()) > 16_384 then
                            invalidOp "capture metadata exceeds 16 KiB."

                        Some(value.Clone())
                    | _ -> invalidOp "capture must be an object."

                if capture.IsSome && not contextOnly then
                    invalidOp "capture requires context_only."

                let target =
                    match selector, sessionId with
                    | Some selector, None ->
                        MessageTarget.Selector(
                            selector,
                            optionalString root "workdir",
                            optionalString root "model",
                            optionalString root "reasoning_effort"
                        )
                    | None, Some id ->
                        if
                            [ "workdir"; "model"; "reasoning_effort" ]
                            |> List.exists (fun name -> (optionalString root name).IsSome)
                        then
                            invalidOp "workdir, model, and reasoning_effort are accepted only with a root selector."

                        MessageTarget.Session id
                    | _ -> invalidOp "Exactly one of session and session_id is required."

                Ok(
                    Request.Message
                        { id = id
                          target = target
                          text = requiredString root "text"
                          attachments = stringList "attachments"
                          captures = stringList "captures"
                          context_only = contextOnly
                          capture = capture }
                )
            | "sessions" -> Ok(Request.Sessions(id, SessionsQuery.ofJson root))
            | "control" -> Ok(Request.Control(id, ControlRequest.ofJson (requiredString root "control") root))
            | "workspace"
            | "settings"
            | "history" as kind ->
                let name =
                    match kind with
                    | "history" -> "history"
                    | _ -> requiredString root "operation"

                let operation = RequestOperation.parse kind name

                match operation with
                | RequestOperation.Workspace workspace ->
                    Ok(Request.Workspace(id, WorkspaceRequest.ofJson workspace root))
                | RequestOperation.Settings settings -> Ok(Request.Settings(id, SettingsRequest.ofJson settings root))
                | RequestOperation.History -> Ok(Request.ReadHistory(id, HistoryRead.ofJson root))
            | "rename" ->
                if
                    names
                    |> List.exists (fun name -> not (Set.contains name (set [ "kind"; "id"; "session_id"; "title" ])))
                then
                    invalidOp "Unknown rename field."

                Ok(
                    Request.Rename(
                        id,
                        { session_id = identity root "session_id"
                          title = requiredString root "title" }
                    )
                )
            | _ -> invalidOp "Unknown request kind."
        with
        | :? JsonException as failure ->
            Error
                { id = requestId
                  session = None
                  text = failure.Message }
        | :? InvalidOperationException as failure ->
            Error
                { id = requestId
                  session = None
                  text = failure.Message }
        | :? Collections.Generic.KeyNotFoundException ->
            Error
                { id = requestId
                  session = None
                  text = "A required property is missing." }
        | :? EncoderFallbackException ->
            Error
                { id = requestId
                  session = None
                  text = "Input is not valid UTF-8 text." }

    let encode notification =
        let root = JsonObject()
        let text name (value: string) = root.Add(name, JsonValue.Create value)
        let number name (value: int64) = root.Add(name, JsonValue.Create value)
        let optional name value = value |> Option.iter (text name)

        match notification with
        | Notification.Quitting id ->
            text "kind" "quitting"
            text "id" id
        | Notification.Host host ->
            text "kind" "host"
            number "protocol_version" 1L
            text "instance" host.instance

            text
                "mode"
                (match host.mode with
                 | HostMode.Standalone -> "standalone"
                 | HostMode.Shared -> "shared")
        | Notification.Accepted(id, session, input, sequence) ->
            text "kind" "accepted"
            text "id" id
            text "session" session
            text "input" input
            number "sequence" sequence
        | Notification.Session snapshot ->
            text "kind" "session"

            for field in (JsonSerializer.SerializeToElement snapshot).EnumerateObject() do
                root.Add(field.Name, JsonNode.Parse(field.Value.GetRawText()))
        | Notification.Call snapshot ->
            text "kind" "call"

            for field in (JsonSerializer.SerializeToElement snapshot).EnumerateObject() do
                root.Add(field.Name, JsonNode.Parse(field.Value.GetRawText()))
        | Notification.Control(session, input, sequence, body) ->
            text "kind" "control"
            text "session" session
            text "input" input
            number "sequence" sequence
            text "text" body
        | Notification.Reply(session, call, sequence, body, turn) ->
            text "kind" "reply"
            text "session" session
            text "call" call
            number "sequence" sequence
            text "text" body
            optional "turn" turn
        | Notification.Delta(session, turn, reasoning, body) ->
            text "kind" "delta"
            text "session" session
            text "turn" turn
            text "content_kind" (if reasoning then "reasoning" else "text")
            text "text" body
        | Notification.Workspace(id, reply) ->
            text "kind" "workspace"
            text "id" id
            text "operation" (WorkspaceOperation.name (WorkspaceReply.operation reply))
            root["items"] <- JsonNode.Parse((WorkspaceReply.toJson reply).GetRawText())
        | Notification.Settings(id, snapshot) ->
            text "kind" "settings"
            text "id" id
            root["items"] <- JsonSerializer.SerializeToNode snapshot
        | Notification.History(id, reply) ->
            text "kind" "history"
            text "id" id
            text "view" (HistoryReply.view reply)
            root.Add("items", JsonNode.Parse((HistoryReply.encode reply).GetRawText()))
        | Notification.Sessions(id, page) ->
            text "kind" "sessions"
            text "id" id
            root.Add("items", JsonNode.Parse((SessionPage.encode page).GetRawText()))
        | Notification.Capabilities(id, page) ->
            text "kind" "settings"
            text "id" id
            root["items"] <- JsonSerializer.SerializeToNode page
        | Notification.Renamed(id, session) ->
            text "kind" "renamed"
            text "id" id
            root["items"] <- JsonSerializer.SerializeToNode {| session = session |}
        | Notification.Problem problem ->
            text "kind" "problem"
            optional "id" problem.id
            optional "session" problem.session
            text "text" problem.text
        | Notification.HistoryLimit retainedBytes ->
            text "kind" "history_limit"

            match retainedBytes with
            | Some count -> number "retained_bytes" count
            | None -> root.Add("retained_bytes", null)

        root.ToJsonString()

type LineReader(stream: Stream, maximumBytes: int) =
    let buffer = Array.zeroCreate<byte> 4096
    let mutable offset = 0
    let mutable available = 0
    let utf8 = UTF8Encoding(false, true)

    do
        if maximumBytes < 1 then
            invalidArg "maximumBytes" "Expected a positive line limit."

    member _.Read(cancellation: CancellationToken) =
        task {
            use line = new MemoryStream()
            let mutable finished = false
            let mutable eof = false
            let mutable overflow = false

            while not finished do
                if offset = available then
                    let! count = stream.ReadAsync(buffer.AsMemory(), cancellation)
                    offset <- 0
                    available <- count

                    if count = 0 then
                        eof <- true
                        finished <- true

                if not finished then
                    let value = buffer[offset]
                    offset <- offset + 1

                    if value = 10uy then
                        finished <- true
                    elif line.Length < int64 maximumBytes then
                        line.WriteByte value
                    else
                        overflow <- true

            if eof && line.Length = 0L && not overflow then
                return None
            elif overflow then
                return Some(Error "Input line exceeds its byte limit.")
            else
                try
                    let decoded = utf8.GetString(line.ToArray())

                    let text =
                        if not eof && decoded.EndsWith('\r') then
                            decoded[.. decoded.Length - 2]
                        else
                            decoded

                    return Some(Ok text)
                with :? DecoderFallbackException ->
                    return Some(Error "Input line is not valid UTF-8.")
        }
