namespace Galatea.Protocol

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.App.ResultWorkflow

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

type RenameRequest = { session_id: string; title: string }

[<RequireQualifiedAccess>]
type Request =
    | Message of Message
    | Diagnostics of id: string * session: string * call: string option
    | Answer of id: string * session: string * question: string * text: string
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
        | Request.Diagnostics(id, _, _)
        | Request.Answer(id, _, _, _)
        | Request.Sessions(id, _)
        | Request.Rename(id, _)
        | Request.Control(id, _)
        | Request.ReadHistory(id, _)
        | Request.Workspace(id, _)
        | Request.Settings(id, _)
        | Request.QuitAgent id -> id

    let responseKind =
        function
        | Request.Answer _
        | Request.Control _
        | Request.Message _ -> "accepted"
        | Request.Diagnostics _ -> "diagnostics"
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
    | Diagnostics of id: string * data: JsonElement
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
        | Notification.Diagnostics(id, _) -> Some(id, Some "diagnostics")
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

            let scopedMatch =
                match request, notification with
                | Request.Answer(_, session, _, _), Notification.Accepted(_, target, _, _) -> session = target
                | Request.Diagnostics(_, session, call), Notification.Diagnostics(_, data) ->
                    let text name =
                        if data.ValueKind <> JsonValueKind.Object then
                            None
                        else
                            match data.TryGetProperty(name: string) with
                            | true, value when value.ValueKind = JsonValueKind.String ->
                                value.GetString() |> Option.ofObj
                            | _ -> None

                    text "session_id" = Some session && (call.IsNone || text "call_id" = call)
                | _ -> true

            id = Request.id request
            && (kind.IsNone || kind = Some(Request.responseKind request))
            && settingsMatch
            && workspaceMatch
            && historyMatch
            && renameMatch
            && scopedMatch
        | None -> false

type IClientConnection =
    abstract Read: CancellationToken -> Task<Result<Notification, string> option>
    abstract Send: Request * CancellationToken -> Task<Result<unit, ProtocolProblem>>
    abstract Reconnect: CancellationToken -> Task<IClientConnection>
    abstract Close: unit -> Task

/// Shapes of the single-object client requests. Field names are the JSON member names.
/// Text members that accept null as absent, and `capture`, which accepts only an object, are `JsonElement` members.
module RequestWire =
    type Diagnostics =
        { kind: string
          id: string
          session_id: string
          call_id: JsonElement }

    type Answer =
        { kind: string
          id: string
          session_id: string
          question_id: string
          text: string }

    type Quit = { kind: string; id: string }

    type Submit =
        { kind: string
          id: string
          session: JsonElement
          session_id: JsonElement
          text: string
          workdir: JsonElement
          attachments: string list option
          captures: string list option
          model: JsonElement
          reasoning_effort: JsonElement
          context_only: bool option
          capture: JsonElement }

    type Rename =
        { kind: string
          id: string
          session_id: string
          title: string }

module Protocol =
    let private identity = RequestChecks.identity

    let private diagnostics id root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<RequestWire.Diagnostics> root
            let! session = identity "$.session_id" wire.session_id
            let! call = RequestChecks.optionalText "$.call_id" wire.call_id
            return Request.Diagnostics(id, session, call)
        }

    let private answer id root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<RequestWire.Answer> root
            let! session = identity "$.session_id" wire.session_id
            let! question = identity "$.question_id" wire.question_id

            let fits =
                RequestChecks.utf8Length wire.text
                |> Option.exists (fun length -> int64 length <= ClientLimits.maxMessageUtf8Bytes)

            do!
                check
                    (not (RequestChecks.isBlank wire.text) && fits)
                    "$.text must be nonempty and fit the message limit."

            return Request.Answer(id, session, question, wire.text)
        }

    let private quit id root =
        Galatea.Runtime.StrictJson.decodeElement<RequestWire.Quit> root
        |> Result.map (fun _ -> Request.QuitAgent id)

    let private rename id root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<RequestWire.Rename> root
            let! session = identity "$.session_id" wire.session_id

            return
                Request.Rename(
                    id,
                    { session_id = session
                      title = wire.title }
                )
        }

    let private messageTarget (wire: RequestWire.Submit) =
        result {
            let! selector = RequestChecks.optionalText "$.session" wire.session
            let! selector = selector |> traverseOption (identity "$.session")
            let! sessionId = RequestChecks.optionalText "$.session_id" wire.session_id
            let! sessionId = sessionId |> traverseOption (identity "$.session_id")
            let! workdir = RequestChecks.optionalText "$.workdir" wire.workdir
            let! model = RequestChecks.optionalText "$.model" wire.model
            let! effort = RequestChecks.optionalText "$.reasoning_effort" wire.reasoning_effort

            match selector, sessionId with
            | Some selector, None -> return MessageTarget.Selector(selector, workdir, model, effort)
            | None, Some id ->
                do!
                    check
                        (workdir.IsNone && model.IsNone && effort.IsNone)
                        "$.session_id cannot be combined with workdir, model, or reasoning_effort."

                return MessageTarget.Session id
            | _ -> return! Error "$ requires exactly one of session and session_id."
        }

    let private messageCapture (wire: RequestWire.Submit) =
        match wire.capture.ValueKind with
        | JsonValueKind.Undefined -> Ok None
        | JsonValueKind.Object ->
            match RequestChecks.utf8Length (wire.capture.GetRawText()) with
            | Some length when length <= 16_384 -> Ok(Some(wire.capture.Clone()))
            | _ -> Error "$.capture metadata exceeds 16 KiB."
        | _ -> Error "$.capture must be an object."

    let private message id root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<RequestWire.Submit> root
            let! target = messageTarget wire
            let! capture = messageCapture wire
            let contextOnly = defaultArg wire.context_only false
            do! check (capture.IsNone || contextOnly) "$.capture requires context_only."

            return
                Request.Message
                    { id = id
                      target = target
                      text = wire.text
                      attachments = defaultArg wire.attachments []
                      captures = defaultArg wire.captures []
                      context_only = contextOnly
                      capture = capture }
        }

    let private requestCases id =
        [ "diagnostics", diagnostics id
          "answer", answer id
          "quit_agent", quit id
          "message", message id
          "sessions", SessionsQuery.decode >> Result.map (fun query -> Request.Sessions(id, query))
          "control",
          ControlRequest.decode
          >> Result.map (fun request -> Request.Control(id, request))
          "workspace",
          WorkspaceRequest.decode
          >> Result.map (fun request -> Request.Workspace(id, request))
          "settings",
          SettingsRequest.decode
          >> Result.map (fun request -> Request.Settings(id, request))
          "history",
          HistoryRead.decode
          >> Result.map (fun request -> Request.ReadHistory(id, request))
          "rename", rename id ]

    let private readId (root: JsonElement) =
        match root.EnumerateObject() |> Seq.filter _.NameEquals("id") |> Seq.toList with
        | [ property ] when property.Value.ValueKind = JsonValueKind.String ->
            RequestChecks.tryText property.Value
            |> ofOption "$.id must be valid text."
            |> Result.bind (identity "$.id")
        | [ _ ] -> Error "$.id has the wrong value type"
        | [] -> Error "$.id is required"
        | _ -> Error "$.id is repeated"

    let private problem id text =
        Error { id = id; session = None; text = text }

    /// Reads `id` first, so that every later failure names the request it belongs to.
    let private decodeRoot (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            problem None "$ must be an object"
        else
            match readId root with
            | Error text -> problem None text
            | Ok id ->
                match Galatea.Runtime.StrictJson.decodeTaggedElement "kind" (requestCases id) root with
                | Ok request -> Ok request
                | Error text -> problem (Some id) text

    let decode maximumBytes (line: string) : Result<Request, ProtocolProblem> =
        match RequestChecks.utf8Length line with
        | None -> problem None "Input is not valid UTF-8 text."
        | Some length when length > maximumBytes -> problem None "Input line exceeds its byte limit."
        | Some _ ->
            try
                use document = JsonDocument.Parse line
                decodeRoot document.RootElement
            with :? JsonException as failure ->
                problem None failure.Message

    let encode notification =
        let root =
            match notification with
            | Notification.Session snapshot -> (JsonSerializer.SerializeToNode snapshot |> nonNull).AsObject()
            | Notification.Call snapshot -> (JsonSerializer.SerializeToNode snapshot |> nonNull).AsObject()
            | _ -> JsonObject()

        let text name (value: string) = root.Add(name, JsonValue.Create value)
        let number name (value: int64) = root.Add(name, JsonValue.Create value)
        let optional name value = value |> Option.iter (text name)

        match notification with
        | Notification.Diagnostics(id, data) ->
            text "kind" "diagnostics"
            text "id" id
            root.Add("data", JsonSerializer.SerializeToNode data)
        | Notification.Quitting id ->
            text "kind" "quitting"
            text "id" id
        | Notification.Host host ->
            text "kind" "host"
            number "protocol_version" 4L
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
        | Notification.Session _ -> text "kind" "session"
        | Notification.Call _ -> text "kind" "call"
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
            root["items"] <- WorkspaceReply.toJson reply
        | Notification.Settings(id, snapshot) ->
            text "kind" "settings"
            text "id" id
            root["items"] <- JsonSerializer.SerializeToNode snapshot
        | Notification.History(id, reply) ->
            text "kind" "history"
            text "id" id
            text "view" (HistoryReply.view reply)
            root.Add("items", HistoryReply.encode reply)
        | Notification.Sessions(id, page) ->
            text "kind" "sessions"
            text "id" id
            root.Add("items", SessionPage.encode page)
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
