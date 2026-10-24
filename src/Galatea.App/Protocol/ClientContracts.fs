namespace Galatea.Protocol

open System
open System.Text.Json
open System.Text.Json.Nodes

/// Strict readers for client wire objects. A JSON null equals an absent field, and
/// each error names the field it rejects.
module WireJson =
    let optionalText (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | false, _ -> None
        | true, value when value.ValueKind = JsonValueKind.Null -> None
        | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
        | _ -> invalidOp (name + " must be text.")

    let text root name =
        optionalText root name
        |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

    let flag (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | false, _ -> false
        | true, value when value.ValueKind = JsonValueKind.True -> true
        | true, value when value.ValueKind = JsonValueKind.False -> false
        | _ -> invalidOp (name + " must be a boolean.")

    let optionalInt64 (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | false, _ -> None
        | true, value ->
            let mutable number = 0L

            if value.ValueKind <> JsonValueKind.Number || not (value.TryGetInt64(&number)) then
                invalidOp (name + " must be an integer.")

            Some number

    /// Rejects duplicate and unknown members of one object kind.
    let fields (kind: string) (allowed: Set<string>) (root: JsonElement) =
        let names = root.EnumerateObject() |> Seq.map _.Name |> Seq.toList

        if (Set.ofList names).Count <> names.Length then
            invalidOp ("Duplicate " + kind + " field.")

        if names |> List.exists (fun name -> not (Set.contains name allowed)) then
            invalidOp ("Unknown " + kind + " field.")

/// Stable filters for an authorized, paged Session listing.
type SessionsQuery =
    { session_id: string option
      query: string option
      directory: string option
      state: SessionRunState option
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

        WireJson.fields "sessions" allowed root
        let text = WireJson.optionalText root
        let flag = WireJson.flag root

        let pageSize =
            WireJson.optionalInt64 root "page_size"
            |> Option.map (fun count ->
                if count < 1L || count > 100L then
                    invalidOp "page_size must be between 1 and 100."

                int count)

        { session_id = text "session_id"
          query = text "query"
          directory = text "directory"
          state = text "state" |> Option.map SessionRunState.ofKey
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
        optional "state" (query.state |> Option.map _.key)
        optional "cursor" query.cursor

        if query.include_ended then
            root.Add("include_ended", JsonValue.Create true)

        if query.attention_only then
            root.Add("attention_only", JsonValue.Create true)

        query.page_size
        |> Option.iter (fun count -> root.Add("page_size", JsonValue.Create count))

        JsonSerializer.SerializeToElement root

type HistoryPart =
    { kind: ContentPartKind
      text: string option
      digest: string option
      media_type: string option
      byte_length: int64 option
      preview: string option }

/// A neutral retained conversation item; metadata remains an operation-specific payload.
type HistoryItem =
    { id: string
      record: RecordId option
      session: string
      sequence: int64
      recorded_at_ms: int64
      kind: ItemKind
      label: string
      tool: string option
      text: string option
      state: ItemState option
      call: string option
      turn: string option

      source: string option
      parts: HistoryPart list
      part_count: int
      arguments: string option
      metadata: JsonElement option
      availability: ContentAvailability }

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
            session = text decoded.session
            kind =
                if isNull (box decoded.kind) then
                    ItemKind.Other ""
                else
                    decoded.kind
            label = text decoded.label
            availability =
                if isNull (box decoded.availability) then
                    ContentAvailability.Other ""
                else
                    decoded.availability
            parts = parts
            part_count = partCount }

/// A complete goal definition submitted by a client.
type GoalDefinitionRequest = { objective: string }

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
                  "clear" ]

        WireJson.fields "goal" allowed root
        let text = WireJson.text root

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
                    || [ "objective" ] |> List.exists (fun field -> fst (root.TryGetProperty field))
                then
                    invalidOp "Clearing a goal requires clear:true and no definition fields."

                None
            | _ -> Some { objective = text "objective" }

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
        | Some definition -> root["objective"] <- JsonValue.Create definition.objective

        JsonSerializer.SerializeToElement root

/// Byte ranges and history queries are decoded before client or backend state handling.
type HistoryRange = { offset: int64; maximumBytes: int }

type ConversationQuery =
    { query: string option
      around: RecordId option
      record: RecordId option
      cursor: string option
      after: int64 option
      through: int64 option
      pageSize: int }

module ConversationQuery =
    let empty =
        { query = None
          around = None
          record = None
          cursor = None
          after = None
          through = None
          pageSize = 20 }

[<RequireQualifiedAccess>]
type HistoryReadView =
    | ContentBytes of digest: string * range: HistoryRange
    | RecordText of record: RecordId * entry: string option * field: RecordField * range: HistoryRange
    | Conversation of ConversationQuery

type HistoryRead =
    { session: string
      view: HistoryReadView }

module private LegacyHistoryIdentity =
    let private split (value: string) =
        match value.Split(':', 2) with
        | [| prefix; rest |] -> prefix, rest
        | _ -> value, ""

    let record value =
        let prefix, rest = split value

        match prefix with
        | "stream"
        | "reply" ->
            let identity = rest.Split(':', 2)[0]

            if String.IsNullOrWhiteSpace identity then
                invalidOp "Record identity is malformed."

            "observation:" + identity
        | _ -> value

    let anchor value =
        let prefix, rest = split (record value)

        match prefix with
        | "input"
        | "control"
        | "call"
        | "observation" ->
            if String.IsNullOrWhiteSpace rest then
                invalidOp "Record identity is malformed."

            rest
        | _ -> value

module HistoryRead =
    let ofJson (root: JsonElement) =
        let text = WireJson.optionalText root
        let required = WireJson.text root

        let number name fallback =
            WireJson.optionalInt64 root name |> Option.defaultValue fallback

        let bounded name fallback maximum =
            let value = number name (int64 fallback)

            if value < 1L || value > int64 maximum then
                invalidOp (name + " is outside its supported range.")

            int value

        let position name =
            WireJson.optionalInt64 root name
            |> Option.map (fun value ->
                if value < 0L then
                    invalidOp (name + " must be nonnegative.")

                value)

        let range () =
            let offset = number "offset" 0L

            if offset < 0L then
                invalidOp "offset must be nonnegative."

            { offset = offset
              maximumBytes = bounded "maximum_bytes" 16_384 16_384 }

        match text "view" with
        | Some("content_bytes" | "record_text" | "conversation" as view) ->
            let fields =
                match view with
                | "content_bytes" -> [ "digest"; "offset"; "maximum_bytes" ]
                | "record_text" -> [ "record"; "entry"; "field"; "offset"; "maximum_bytes" ]
                | _ -> [ "query"; "around"; "record"; "cursor"; "after"; "through"; "page_size" ]

            WireJson.fields "history" (set ([ "kind"; "id"; "view"; "session_id" ] @ fields)) root

            let session = required "session_id"

            if String.IsNullOrWhiteSpace session then
                invalidOp "History reads require a nonempty session_id."

            let view =
                match view with
                | "content_bytes" -> HistoryReadView.ContentBytes(required "digest", range ())
                | "record_text" ->
                    HistoryReadView.RecordText(
                        required "record" |> LegacyHistoryIdentity.record |> RecordId.create,
                        text "entry",
                        text "field"
                        |> Option.map RecordField.ofKey
                        |> Option.defaultValue RecordField.Text,
                        range ()
                    )
                | _ ->
                    HistoryReadView.Conversation
                        { query = text "query"
                          around = text "around" |> Option.map (LegacyHistoryIdentity.anchor >> RecordId.create)
                          record = text "record" |> Option.map (LegacyHistoryIdentity.anchor >> RecordId.create)
                          cursor = text "cursor"
                          after = position "after"
                          through = position "through"
                          pageSize = bounded "page_size" 20 32 }

            { session = session; view = view }
        | Some other -> invalidOp ("Unknown history view: " + other)
        | None -> invalidOp "History queries require a view."

    let toJson id (request: HistoryRead) =
        let root = JsonObject()
        root["kind"] <- JsonValue.Create "history"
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
            text "record" record.value
            optional "entry" entry
            text "field" field.key
            range slice
        | HistoryReadView.Conversation query ->
            text "view" "conversation"
            optional "query" query.query
            optional "around" (query.around |> Option.map _.value)
            optional "record" (query.record |> Option.map _.value)
            optional "cursor" query.cursor

            query.after
            |> Option.iter (fun value -> root["after"] <- JsonValue.Create value)

            query.through
            |> Option.iter (fun value -> root["through"] <- JsonValue.Create value)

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

[<RequireQualifiedAccess>]
type ControlRequest =
    | Pause of session: string
    | Resume of session: string
    | Cancel of session: string
    | Close of session: string
    | Compact of session: string
    | WithdrawInput of session: string * input: string
    | Budget of session: string * tokens: int64
    | Bind of session: string * change: BindingRequest
    | Goal of GoalRequest

module ControlRequest =
    let private text = WireJson.text
    let private optional = WireJson.optionalText

    let private fields (allowed: string list) =
        WireJson.fields "control" (Set.ofList allowed)

    let ofJson operation (root: JsonElement) =
        if operation = "resolve" then
            invalidOp
                "resolve is no longer supported. Send observations as a new message; tool outcomes cannot be replaced."

        if operation = "goal" then
            ControlRequest.Goal(GoalRequest.ofJson root)
        else
            let allowed =
                match operation with
                | "budget" -> [ "session"; "tokens" ]
                | "withdraw_input" -> [ "session"; "input_id" ]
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

            let session = text root "session"

            match operation with
            | "pause" -> ControlRequest.Pause session
            | "resume" -> ControlRequest.Resume session
            | "cancel" -> ControlRequest.Cancel session
            | "close" -> ControlRequest.Close session
            | "compact" -> ControlRequest.Compact session
            | "withdraw_input" -> ControlRequest.WithdrawInput(session, text root "input_id")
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
            | ControlRequest.WithdrawInput(session, input) ->
                operation "withdraw_input" session
                text "input_id" input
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
            | ControlRequest.Goal _ -> ()

            JsonSerializer.SerializeToElement root
