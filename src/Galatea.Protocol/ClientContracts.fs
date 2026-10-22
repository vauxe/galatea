namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Nodes

/// Stable filters for an authorized, paged Session listing.
type SessionsQuery =
    { session_id: string option
      query: string option
      directory: string option
      state: string option
      include_ended: bool
      attention_only: bool
      cursor: string option
      page_size: int option }

module SessionsQuery =
    let empty =
        { session_id = None
          query = None
          directory = None
          state = None
          include_ended = false
          attention_only = false
          cursor = None
          page_size = None }

    let ofJson (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            invalidOp "A sessions query must be an object."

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

        if
            root.EnumerateObject()
            |> Seq.exists (fun field -> not (allowed.Contains field.Name))
        then
            invalidOp "Unknown sessions field."

        let text name =
            match root.TryGetProperty(name: string) with
            | false, _ -> None
            | true, value when value.ValueKind = JsonValueKind.Null -> None
            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
            | _ -> invalidOp (name + " must be text.")

        let flag name =
            match root.TryGetProperty(name: string) with
            | false, _ -> false
            | true, value when value.ValueKind = JsonValueKind.True -> true
            | true, value when value.ValueKind = JsonValueKind.False -> false
            | _ -> invalidOp (name + " must be a boolean.")

        let pageSize =
            match root.TryGetProperty "page_size" with
            | false, _ -> None
            | true, value ->
                let mutable count = 0

                if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt32(&count)) then
                    invalidOp "page_size must be an integer."

                if count < 1 || count > 100 then
                    invalidOp "page_size must be between 1 and 100."

                Some count

        { session_id = text "session_id"
          query = text "query"
          directory = text "directory"
          state = text "state"
          include_ended = flag "include_ended"
          attention_only = flag "attention_only"
          cursor = text "cursor"
          page_size = pageSize }

    let toJson id (query: SessionsQuery) =
        let root = JsonObject()
        root.Add("kind", JsonValue.Create "sessions")
        root.Add("id", JsonValue.Create(id: string))

        let optional name value =
            value
            |> Option.iter (fun (text: string) -> root.Add(name, JsonValue.Create text))

        optional "session_id" query.session_id
        optional "query" query.query
        optional "directory" query.directory
        optional "state" query.state
        optional "cursor" query.cursor

        if query.include_ended then
            root.Add("include_ended", JsonValue.Create true)

        if query.attention_only then
            root.Add("attention_only", JsonValue.Create true)

        query.page_size
        |> Option.iter (fun count -> root.Add("page_size", JsonValue.Create count))

        JsonSerializer.SerializeToElement root

type HistoryPart =
    { kind: string
      text: string option
      digest: string option
      media_type: string option
      byte_length: int64 option
      preview: string option }

/// A neutral retained conversation item; metadata remains an operation-specific payload.
type HistoryItem =
    { id: string
      record: string
      session: string
      sequence: int64
      recorded_at_ms: int64
      kind: string
      label: string
      text: string option
      state: string option
      call: string option
      turn: string option
      attempt: string option
      source: string option
      principal: string option
      channel: string option
      parts: HistoryPart list
      part_count: int
      arguments: string option
      metadata: JsonElement option
      availability: string }

module HistoryItem =
    let ofJson (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            raise (JsonException "A history item must be an object.")

        let decoded =
            value.Deserialize<HistoryItem>()
            |> Option.ofObj
            |> Option.defaultWith (fun () -> raise (JsonException "A history item is required."))

        let text (value: string | null) =
            match value with
            | null -> ""
            | value -> value

        let parts = if isNull (box decoded.parts) then [] else decoded.parts

        let partCount =
            match value.TryGetProperty "part_count" with
            | true, _ -> decoded.part_count
            | false, _ -> parts.Length

        { decoded with
            id = text decoded.id
            record = text decoded.record
            session = text decoded.session
            kind = text decoded.kind
            label = text decoded.label
            availability = text decoded.availability
            parts = parts
            part_count = partCount }

/// A complete goal definition submitted by a client.
type GoalDefinitionRequest =
    { objective: string
      requirements: string list
      deadline: string option }

type GoalRequest =
    { session: string
      expected_revision: int64
      definition: GoalDefinitionRequest option }

module GoalRequest =
    let ofJson (root: JsonElement) =
        let allowed =
            set
                [ "kind"
                  "id"
                  "control"
                  "session"
                  "expected_revision"
                  "objective"
                  "requirements"
                  "deadline"
                  "clear" ]

        if
            root.EnumerateObject()
            |> Seq.exists (fun field -> not (allowed.Contains field.Name))
        then
            invalidOp "Unknown goal field."

        let text name =
            let value = root.GetProperty(name: string)

            if value.ValueKind <> JsonValueKind.String then
                invalidOp (name + " must be text.")

            value.GetString()
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp "Expected text.")

        let revision = root.GetProperty("expected_revision")
        let mutable expected = 0L

        if
            revision.ValueKind <> JsonValueKind.Number
            || not (revision.TryGetInt64(&expected))
            || expected < 0L
        then
            invalidOp "expected_revision must be a nonnegative integer."

        let definition =
            match root.TryGetProperty "clear" with
            | true, clear ->
                if
                    clear.ValueKind <> JsonValueKind.True
                    || [ "objective"; "requirements"; "deadline" ]
                       |> List.exists (fun field -> fst (root.TryGetProperty field))
                then
                    invalidOp "Clearing a goal requires clear:true and no definition fields."

                None
            | _ ->
                let requirements =
                    match root.TryGetProperty "requirements" with
                    | false, _ -> []
                    | true, values when values.ValueKind = JsonValueKind.Array ->
                        values.EnumerateArray()
                        |> Seq.map (fun value ->
                            if value.ValueKind <> JsonValueKind.String then
                                invalidOp "A requirement must be text."

                            let name =
                                value.GetString()
                                |> Option.ofObj
                                |> Option.defaultWith (fun () -> invalidOp "Expected text.")

                            if
                                String.IsNullOrWhiteSpace name
                                || System.Text.Encoding.UTF8.GetByteCount name > 256
                            then
                                invalidOp "A requirement must be nonempty and at most 256 UTF-8 bytes."

                            name)
                        |> Seq.toList
                    | _ -> invalidOp "requirements must be an array."

                Some
                    { objective = text "objective"
                      requirements = requirements
                      deadline =
                        if fst (root.TryGetProperty "deadline") then
                            Some(text "deadline")
                        else
                            None }

        { session = text "session"
          expected_revision = expected
          definition = definition }

    let toJson id (request: GoalRequest) =
        let root = JsonObject()
        root["kind"] <- JsonValue.Create "control"
        root["control"] <- JsonValue.Create "goal"
        root["id"] <- JsonValue.Create(id: string)
        root["session"] <- JsonValue.Create request.session
        root["expected_revision"] <- JsonValue.Create request.expected_revision

        match request.definition with
        | None -> root["clear"] <- JsonValue.Create true
        | Some definition ->
            root["objective"] <- JsonValue.Create definition.objective
            root["requirements"] <- JsonSerializer.SerializeToNode definition.requirements

            definition.deadline
            |> Option.iter (fun value -> root["deadline"] <- JsonValue.Create value)

        JsonSerializer.SerializeToElement root

/// Byte ranges and history queries are decoded before client or backend state handling.
type HistoryRange = { offset: int64; maximumBytes: int }

type ConversationQuery =
    { query: string option
      around: string option
      record: string option
      cursor: string option
      pageSize: int }

[<RequireQualifiedAccess>]
type HistoryReadView =
    | ContentBytes of digest: string * range: HistoryRange
    | RecordText of record: string * entry: string option * field: string * range: HistoryRange
    | Conversation of ConversationQuery

type HistoryRead =
    { session: string
      view: HistoryReadView }

module HistoryRead =
    let tryDecode (root: JsonElement) =
        let text name =
            match root.TryGetProperty(name: string) with
            | false, _ -> None
            | true, value when value.ValueKind = JsonValueKind.Null -> None
            | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
            | _ -> invalidOp (name + " must be text.")

        let required name =
            text name |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

        let number name fallback =
            match root.TryGetProperty(name: string) with
            | false, _ -> fallback
            | true, value ->
                let mutable number = 0L

                if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt64(&number)) then
                    invalidOp (name + " must be an integer.")

                number

        let bounded name fallback maximum =
            let value = number name (int64 fallback)

            if value < 1L || value > int64 maximum then
                invalidOp (name + " is outside its supported range.")

            int value

        let range () =
            let offset = number "offset" 0L

            if offset < 0L then
                invalidOp "offset must be nonnegative."

            { offset = offset
              maximumBytes = bounded "maximum_bytes" 16_384 16_384 }

        match text "view" with
        | Some("content_bytes" | "record_text" | "conversation" as view) ->
            let session =
                text "session_id"
                |> Option.orElse (if view = "conversation" then text "session" else None)
                |> Option.defaultWith (fun () -> invalidOp "History reads require session_id.")

            let view =
                match view with
                | "content_bytes" -> HistoryReadView.ContentBytes(required "digest", range ())
                | "record_text" ->
                    HistoryReadView.RecordText(
                        required "record",
                        text "entry",
                        text "field" |> Option.defaultValue "text",
                        range ()
                    )
                | _ ->
                    HistoryReadView.Conversation
                        { query = text "query"
                          around = text "around"
                          record = text "record"
                          cursor = text "cursor"
                          pageSize = bounded "page_size" 20 100 }

            Some { session = session; view = view }
        | _ -> None

    let toJson id (request: HistoryRead) =
        let root = JsonObject()
        root["kind"] <- JsonValue.Create "recall"
        root["id"] <- JsonValue.Create(id: string)
        root["session_id"] <- JsonValue.Create request.session
        let text (name: string) (value: string) = root[name] <- JsonValue.Create value
        let optional name value = value |> Option.iter (text name)

        let range value =
            root["offset"] <- JsonValue.Create value.offset
            root["maximum_bytes"] <- JsonValue.Create value.maximumBytes

        match request.view with
        | HistoryReadView.ContentBytes(digest, slice) ->
            text "view" "content_bytes"
            text "digest" digest
            range slice
        | HistoryReadView.RecordText(record, entry, field, slice) ->
            text "view" "record_text"
            text "record" record
            optional "entry" entry
            text "field" field
            range slice
        | HistoryReadView.Conversation query ->
            text "view" "conversation"
            optional "query" query.query
            optional "around" query.around
            optional "record" query.record
            optional "cursor" query.cursor
            root["page_size"] <- JsonValue.Create query.pageSize

        JsonSerializer.SerializeToElement root

type BindingRequest =
    { model: string option
      reasoning_effort: string option option
      workdir: string option
      tools: string list option
      read_scope: string list option
      write_scope: string list option }

module BindingRequest =
    let empty =
        { model = None
          reasoning_effort = None
          workdir = None
          tools = None
          read_scope = None
          write_scope = None }

type CheckResultRequest =
    { requirement: string
      version: string option
      verdict: string
      details: string }

[<RequireQualifiedAccess>]
type Resolution =
    | Retry of string
    | Returned of string
    | Check of CheckResultRequest
    | Failed of string

[<RequireQualifiedAccess>]
type ControlRequest =
    | Pause of session: string
    | Resume of session: string
    | Cancel of session: string
    | Close of session: string
    | Compact of session: string
    | Budget of session: string * tokens: int64
    | Bind of session: string * change: BindingRequest
    | Goal of GoalRequest
    | Resolve of call: string * result: Resolution

module ControlRequest =
    let private text (root: JsonElement) name =
        let value = root.GetProperty(name: string)

        if value.ValueKind <> JsonValueKind.String then
            invalidOp (name + " must be text.")

        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

    let private optional (root: JsonElement) name =
        match root.TryGetProperty(name: string) with
        | false, _ -> None
        | true, value when value.ValueKind = JsonValueKind.Null -> None
        | _ -> Some(text root name)

    let private fields allowed (root: JsonElement) =
        let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

        if Set.ofList names |> Set.count <> names.Length then
            invalidOp "Duplicate control field."

        if names |> List.exists (fun name -> not (List.contains name allowed)) then
            invalidOp "Unknown control field."

    let ofJson operation (root: JsonElement) =
        if operation = "goal" then
            ControlRequest.Goal(GoalRequest.ofJson root)
        else
            let allowed =
                match operation with
                | "resolve" -> [ "call"; "resolution"; "text"; "check" ]
                | "budget" -> [ "session"; "tokens" ]
                | "bind" ->
                    [ "session"
                      "model"
                      "reasoning_effort"
                      "workdir"
                      "tools"
                      "read_scope"
                      "write_scope" ]
                | _ -> [ "session" ]

            fields ([ "kind"; "id"; "control" ] @ allowed) root

            if operation = "resolve" then
                let evidence = text root "text"

                let result =
                    match text root "resolution", root.TryGetProperty "check" with
                    | "returned", (true, check) ->
                        fields [ "requirement"; "version"; "verdict" ] check
                        let verdict = text check "verdict"

                        if not (List.contains verdict [ "pass"; "fail"; "unknown" ]) then
                            invalidOp "Check verdict must be pass, fail, or unknown."

                        let version = optional check "version"

                        if verdict = "pass" && version.IsNone then
                            invalidOp "A passing check requires its input digest."

                        Resolution.Check
                            { requirement = text check "requirement"
                              version = version
                              verdict = verdict
                              details = evidence }
                    | _, (true, _) -> invalidOp "Only returned check results accept check evidence."
                    | "returned", _ -> Resolution.Returned evidence
                    | "retry", _ -> Resolution.Retry evidence
                    | "failed", _ -> Resolution.Failed evidence
                    | _ -> invalidOp "Resolution must be retry, returned, or failed."

                ControlRequest.Resolve(text root "call", result)
            else
                let session = text root "session"

                match operation with
                | "pause" -> ControlRequest.Pause session
                | "resume" -> ControlRequest.Resume session
                | "cancel" -> ControlRequest.Cancel session
                | "close" -> ControlRequest.Close session
                | "compact" -> ControlRequest.Compact session
                | "budget" ->
                    let value = root.GetProperty "tokens"
                    let mutable tokens = 0L

                    if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt64(&tokens)) then
                        invalidOp "tokens must be a 64-bit integer."

                    ControlRequest.Budget(session, tokens)
                | "bind" ->
                    let strings name =
                        match root.TryGetProperty(name: string) with
                        | false, _ -> None
                        | true, value ->
                            value.EnumerateArray()
                            |> Seq.map (fun item ->
                                if item.ValueKind <> JsonValueKind.String then
                                    invalidOp (name + " must contain text.")

                                item.GetString() |> Option.ofObj |> Option.defaultValue "")
                            |> Seq.toList
                            |> Some

                    ControlRequest.Bind(
                        session,
                        { model = optional root "model"
                          reasoning_effort =
                            match root.TryGetProperty "reasoning_effort" with
                            | false, _ -> None
                            | _ -> Some(optional root "reasoning_effort")
                          workdir = optional root "workdir"
                          tools = strings "tools"
                          read_scope = strings "read_scope"
                          write_scope = strings "write_scope" }
                    )
                | _ -> invalidOp "Unknown control operation."

    let toJson id control =
        let root = JsonObject()
        let text name (value: string) = root.Add(name, JsonValue.Create value)
        let optional name value = value |> Option.iter (text name)

        let operation name session =
            text "control" name
            text "session" session

        text "kind" "control"
        text "id" id

        match control with
        | ControlRequest.Goal goal -> GoalRequest.toJson id goal
        | _ ->
            match control with
            | ControlRequest.Pause session -> operation "pause" session
            | ControlRequest.Resume session -> operation "resume" session
            | ControlRequest.Cancel session -> operation "cancel" session
            | ControlRequest.Close session -> operation "close" session
            | ControlRequest.Compact session -> operation "compact" session
            | ControlRequest.Budget(session, tokens) ->
                operation "budget" session
                root.Add("tokens", JsonValue.Create tokens)
            | ControlRequest.Bind(session, change) ->
                operation "bind" session
                optional "model" change.model
                optional "workdir" change.workdir

                change.reasoning_effort
                |> Option.iter (fun value -> root.Add("reasoning_effort", JsonSerializer.SerializeToNode value))

                change.tools
                |> Option.iter (fun value -> root.Add("tools", JsonSerializer.SerializeToNode value))

                change.read_scope
                |> Option.iter (fun value -> root.Add("read_scope", JsonSerializer.SerializeToNode value))

                change.write_scope
                |> Option.iter (fun value -> root.Add("write_scope", JsonSerializer.SerializeToNode value))
            | ControlRequest.Resolve(call, result) ->
                text "control" "resolve"
                text "call" call

                let evidence =
                    match result with
                    | Resolution.Retry value ->
                        text "resolution" "retry"
                        value
                    | Resolution.Failed value ->
                        text "resolution" "failed"
                        value
                    | Resolution.Returned value ->
                        text "resolution" "returned"
                        value
                    | Resolution.Check check ->
                        text "resolution" "returned"

                        root.Add(
                            "check",
                            JsonSerializer.SerializeToNode
                                {| requirement = check.requirement
                                   version = check.version
                                   verdict = check.verdict |}
                        )

                        check.details

                text "text" evidence
            | ControlRequest.Goal _ -> ()

            JsonSerializer.SerializeToElement root
