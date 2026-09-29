namespace Galatea.Protocol

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading

module ClientLimits =
    /// Maximum UTF-8 bytes in one message's inline text, including context-only messages.
    let maxMessageUtf8Bytes = 65_536L

type Message =
    { id: string
      session: string option
      session_id: string option
      text: string
      workdir: string option
      attachments: string list
      captures: string list
      model: string option
      reasoning_effort: string option
      context_only: bool
      capture: JsonElement option }

[<RequireQualifiedAccess>]
type Request =
    | Message of Message
    | Initialize of id: string * workdir: string
    | Control of id: string * body: JsonElement
    | Sessions of id: string * body: JsonElement
    | Recall of id: string * body: JsonElement
    | Workspace of id: string * body: JsonElement
    | Settings of id: string * body: JsonElement
    | Rename of id: string * body: JsonElement

module Request =
    let id =
        function
        | Request.Message message -> message.id
        | Request.Initialize(id, _)
        | Request.Control(id, _)
        | Request.Sessions(id, _)
        | Request.Recall(id, _)
        | Request.Workspace(id, _)
        | Request.Settings(id, _)
        | Request.Rename(id, _) -> id

type GoalSnapshot =
    { revision: int64
      state: string
      objective: string
      requirements: string list
      deadline: string option
      reason: string
      versions: Map<string, string>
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
    { session: string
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

type ProtocolProblem = { id: string option; text: string }

[<RequireQualifiedAccess>]
type Notification =
    | Accepted of id: string * session: string * input: string * sequence: int64
    | Session of SessionSnapshot
    | Call of CallSnapshot
    | Reply of
        session: string *
        call: string *
        sequence: int64 *
        text: string *
        turn: string option *
        attempt: string option
    | Goal of session: string * sequence: int64 * snapshot: GoalSnapshot
    | Delta of session: string * turn: string * attempt: string * reasoning: bool * text: string
    | Problem of ProtocolProblem
    | Query of kind: string * id: string * items: JsonElement

module Protocol =
    let private strictUtf8 = UTF8Encoding(false, true)

    let private requiredString (root: JsonElement) name =
        let value = root.GetProperty(name: string)

        if value.ValueKind <> JsonValueKind.String then
            invalidOp (name + " must be text.")

        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

    let private identity root name =
        let value = requiredString root name

        if String.IsNullOrWhiteSpace value || strictUtf8.GetByteCount value > 256 then
            invalidOp (name + " must be nonempty and at most 256 UTF-8 bytes.")

        value

    let private optionalString (root: JsonElement) name =
        match root.TryGetProperty(name: string) with
        | true, value when value.ValueKind = JsonValueKind.Null -> None
        | true, _ -> Some(requiredString root name)
        | _ -> None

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
            | "initialize" ->
                if
                    names
                    |> List.exists (fun name -> not (Set.contains name (set [ "kind"; "id"; "workdir" ])))
                then
                    invalidOp "Unknown initialize field."

                Ok(Request.Initialize(id, requiredString root "workdir"))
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

                if selector.IsSome = sessionId.IsSome then
                    invalidOp "Exactly one of session and session_id is required."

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

                if sessionId.IsSome && (optionalString root "workdir").IsSome then
                    invalidOp "workdir is accepted only with a root selector."

                Ok(
                    Request.Message
                        { id = id
                          session = selector
                          session_id = sessionId
                          text = requiredString root "text"
                          workdir = optionalString root "workdir"
                          attachments = stringList "attachments"
                          captures = stringList "captures"
                          model = optionalString root "model"
                          reasoning_effort = optionalString root "reasoning_effort"
                          context_only = contextOnly
                          capture = capture }
                )
            | "control" -> Ok(Request.Control(id, root.Clone()))
            | "sessions" ->
                let allowed =
                    set
                        [ "kind"
                          "id"
                          "query"
                          "session_id"
                          "directory"
                          "state"
                          "include_ended"
                          "attention_only"
                          "cursor"
                          "page_size" ]

                if names |> List.exists (fun name -> not (Set.contains name allowed)) then
                    invalidOp "Unknown sessions field."

                Ok(Request.Sessions(id, root.Clone()))
            | "recall" -> Ok(Request.Recall(id, root.Clone()))
            | "workspace" -> Ok(Request.Workspace(id, root.Clone()))
            | "settings" -> Ok(Request.Settings(id, root.Clone()))
            | "rename" ->
                if
                    names
                    |> List.exists (fun name -> not (Set.contains name (set [ "kind"; "id"; "session_id"; "title" ])))
                then
                    invalidOp "Unknown rename field."

                identity root "session_id" |> ignore
                requiredString root "title" |> ignore
                Ok(Request.Rename(id, root.Clone()))
            | _ -> invalidOp "Unknown request kind."
        with
        | :? JsonException as failure ->
            Error
                { id = requestId
                  text = failure.Message }
        | :? InvalidOperationException as failure ->
            Error
                { id = requestId
                  text = failure.Message }
        | :? Collections.Generic.KeyNotFoundException ->
            Error
                { id = requestId
                  text = "A required property is missing." }
        | :? EncoderFallbackException ->
            Error
                { id = requestId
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
        | Notification.Reply(session, call, sequence, body, turn, attempt) ->
            text "kind" "reply"
            text "session" session
            text "call" call
            number "sequence" sequence
            text "text" body
            optional "turn" turn
            optional "attempt" attempt
        | Notification.Goal(session, sequence, goal) ->
            text "kind" "goal"
            text "session" session
            number "sequence" sequence
            number "revision" goal.revision
            text "state" goal.state
            text "objective" goal.objective
            text "reason" goal.reason
            optional "deadline" goal.deadline
            root.Add("requirements", JsonSerializer.SerializeToNode goal.requirements)
            root.Add("versions", JsonSerializer.SerializeToNode goal.versions)
            root.Add("evidence", JsonSerializer.SerializeToNode goal.evidence)
            root.Add("waiting_for", JsonSerializer.SerializeToNode goal.waiting_for)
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
            text "text" problem.text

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
