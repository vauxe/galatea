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

[<RequireQualifiedAccess>]
type WorkspaceOperation =
    | List
    | Search
    | Preview
    | GitStatus
    | GitDiff
    | Mkdir
    | Capture

[<RequireQualifiedAccess>]
type SettingsOperation =
    | Get
    | SetDefaults
    | Capabilities

/// The decoded operation is shared by clients and backend handlers.
[<RequireQualifiedAccess>]
type RequestOperation =
    | Workspace of WorkspaceOperation
    | Settings of SettingsOperation
    | Recall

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
        | RequestOperation.Recall -> "recall", None, "recall"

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
        | "recall", _ -> RequestOperation.Recall
        | _ -> invalidOp "Unknown request operation."

type RenameRequest = { session_id: string; title: string }

[<RequireQualifiedAccess>]
type Request =
    | Message of Message
    | Execute of id: string * operation: RequestOperation * arguments: JsonElement
    | Sessions of id: string * query: SessionsQuery
    | Rename of id: string * request: RenameRequest
    | Control of id: string * request: ControlRequest
    | ReadHistory of id: string * request: HistoryRead

module Request =
    let id =
        function
        | Request.Message message -> message.id
        | Request.Execute(id, _, _)
        | Request.Sessions(id, _)
        | Request.Rename(id, _)
        | Request.Control(id, _)
        | Request.ReadHistory(id, _) -> id

    /// Payloads contain operation data only. The encoder owns kind and id.
    let payload operation (value: JsonElement) =
        let _, operationField, _ = RequestOperation.wire operation
        let root = JsonObject()

        for field in value.EnumerateObject() do
            if field.Name <> "kind" && field.Name <> "id" && Some field.Name <> operationField then
                root.Add(field.Name, JsonNode.Parse(field.Value.GetRawText()))

        JsonSerializer.SerializeToElement root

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
        | RequestOperation.Recall ->
            match HistoryRead.tryDecode payload with
            | Some read -> Request.ReadHistory(id, read)
            | None -> Request.Execute(id, request, payload)
        | _ -> Request.Execute(id, request, payload)

    let responseKind =
        function
        | Request.Control _
        | Request.Message _ -> "accepted"
        | Request.Execute(_, operation, _) -> let kind, _, _ = RequestOperation.wire operation in kind
        | Request.ReadHistory _ -> "recall"
        | Request.Sessions _ -> "sessions"
        | Request.Rename _ -> "renamed"

type GoalSnapshot =
    { revision: int64
      state: string
      objective: string
      requirements: string list
      deadline: string option
      reason: string
      evidence: string list
      waiting_for: string list }

type BindingSnapshot =
    { model: string
      reasoning_effort: string option
      workdir: string
      tools: string list
      read_scope: string list
      write_scope: string list }

type ContextSnapshot =
    { estimated_tokens: int64 option
      window_tokens: int64 }

type SessionSnapshot =
    { instance: string
      revision: int64
      session: string
      selector: string
      title: string option
      preview: string
      parent: string option
      state: string
      goal: GoalSnapshot option
      binding: BindingSnapshot
      budget_owner: string
      budget_limit: int64 option
      balance: int64 option
      tokens_charged: int64
      blocked_calls: string list
      running_calls: int
      context: ContextSnapshot }

type CallSnapshot =
    { session: string
      call: string
      target: string
      state: string
      sequence: int64
      attempt: string option
      arguments: string option
      result: string option
      problem: string option
      retry_at: string option }

type ProtocolProblem =
    { id: string option
      session: string option
      text: string }

[<RequireQualifiedAccess>]
type Notification =
    | Accepted of id: string * session: string * input: string * sequence: int64
    | Session of SessionSnapshot
    | Call of CallSnapshot
    | Control of session: string * input: string * sequence: int64 * text: string
    | Reply of
        session: string *
        call: string *
        sequence: int64 *
        text: string *
        turn: string option *
        attempt: string option
    | Delta of session: string * turn: string * attempt: string * reasoning: bool * text: string
    | Problem of ProtocolProblem
    | HistoryLimit of retainedBytes: int64 option
    | Query of kind: string * id: string * items: JsonElement

module Response =
    let key =
        function
        | Notification.Accepted(id, _, _, _) -> Some(id, Some "accepted")
        | Notification.Query(kind, id, _) -> Some(id, Some kind)
        | Notification.Problem { id = Some id } -> Some(id, None)
        | _ -> None

    let matches request notification =
        match key notification with
        | Some(id, kind) ->
            id = Request.id request
            && (kind.IsNone || kind = Some(Request.responseKind request))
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
            | "recall" as kind ->
                let name =
                    match kind with
                    | "recall" -> "recall"
                    | _ -> requiredString root "operation"

                let operation = RequestOperation.parse kind name

                match operation with
                | RequestOperation.Recall ->
                    match HistoryRead.tryDecode root with
                    | Some read -> Ok(Request.ReadHistory(id, read))
                    | None -> Ok(Request.Execute(id, operation, Request.payload operation root))
                | _ -> Ok(Request.Execute(id, operation, Request.payload operation root))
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
        | Notification.Reply(session, call, sequence, body, turn, attempt) ->
            text "kind" "reply"
            text "session" session
            text "call" call
            number "sequence" sequence
            text "text" body
            optional "turn" turn
            optional "attempt" attempt
        | Notification.Delta(session, turn, attempt, reasoning, body) ->
            text "kind" "delta"
            text "session" session
            text "turn" turn
            text "attempt" attempt
            text "content_kind" (if reasoning then "reasoning" else "text")
            text "text" body
        | Notification.Query(queryKind, id, items) ->
            text "kind" queryKind
            text "id" id
            root.Add("items", JsonNode.Parse(items.GetRawText()))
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
