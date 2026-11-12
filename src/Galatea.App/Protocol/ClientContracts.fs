namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.App.ResultWorkflow

/// Checks shared by the client request decoders. Every error starts with its JSON path.
module internal RequestChecks =
    let private strictUtf8 = UTF8Encoding(false, true)

    /// The UTF-8 length of text, or None when the text holds an unpaired surrogate.
    let utf8Length (text: string) =
        try
            Some(strictUtf8.GetByteCount text)
        with :? EncoderFallbackException ->
            None

    let isBlank (value: string) = String.IsNullOrWhiteSpace value

    let identity (path: string) (value: string) =
        match utf8Length value with
        | Some length when length <= 256 && not (isBlank value) -> Ok value
        | _ -> Error(path + " must be nonempty and at most 256 UTF-8 bytes.")

    let nonBlank (path: string) (value: string) =
        check (not (isBlank value)) (path + " must be nonempty.")
        |> Result.map (fun () -> value)

    let blankToNone (value: string option) =
        value |> Option.filter (fun text -> text <> "")

    /// An optional integer inside `minimum..maximum`; an absent value takes `fallback`.
    let bounded (path: string) (fallback: int64) (minimum: int64) (maximum: int64) (value: int64 option) =
        let value = defaultArg value fallback

        if value < minimum || value > maximum then
            Error(path + " is outside its supported range.")
        else
            Ok value

    let size path fallback maximum value =
        bounded path (int64 fallback) 1L (int64 maximum) value |> Result.map int

    let nonnegative (path: string) (value: int64 option) =
        match value with
        | Some number when number < 0L -> Error(path + " must be nonnegative.")
        | _ -> Ok value

    /// The text of a string element, or None for text that holds an unpaired surrogate escape.
    let tryText (element: JsonElement) =
        try
            element.GetString() |> Option.ofObj
        with :? InvalidOperationException ->
            None

    /// Reads a member that may be absent, null, or text. A text member that accepts null as absent
    /// is a `JsonElement` in its wire shape, because `StrictJson` rejects null on `option` members.
    let optionalText (path: string) (element: JsonElement) =
        match element.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.String -> tryText element |> ofOption (path + " must be valid text.") |> Result.map Some
        | _ -> Error(path + " must be text or null.")


/// Checks shared by the host reply decoders. Every error starts with its JSON path.
module internal ReplyChecks =
    let at (path: string) (name: string) = path + "." + name

    let atIndex (path: string) (index: int) = path + "[" + string index + "]"

    /// Decodes an object element under `path`; any other value is an error.
    let wire<'T> (path: string) (element: JsonElement) : Result<'T, string> =
        if element.ValueKind = JsonValueKind.Object then
            Galatea.Runtime.StrictJson.decodeMember<'T> path element
        else
            Error(path + " must be an object")

    /// A `JsonElement` member that must be present, whatever its value.
    let present (path: string) (name: string) (element: JsonElement) =
        check (element.ValueKind <> JsonValueKind.Undefined) (at path name + " is required")
        |> Result.map (fun () -> element)

    /// A member that must be present and may be null.
    let nullable<'T> (path: string) (name: string) (element: JsonElement) =
        Galatea.Runtime.StrictJson.nullable<'T> (at path name) element

    /// A member that older messages may omit or write as null.
    let tolerant<'T> (path: string) (name: string) (element: JsonElement) =
        Galatea.Runtime.StrictJson.absentOrNull<'T> (at path name) element

    let nonBlank (path: string) (name: string) (value: string) =
        check (not (String.IsNullOrWhiteSpace value)) (at path name + " must not be empty.")
        |> Result.map (fun () -> value)

    let nonnegative (path: string) (name: string) (value: int64) =
        check (value >= 0L) (at path name + " must be a nonnegative integer.")
        |> Result.map (fun () -> value)

    let recordId (path: string) (name: string) (value: string) =
        nonBlank path name value |> Result.map RecordId.create

    /// Applies `decode` to each item with the item's indexed path.
    let traverseAt (path: string) (name: string) (decode: string -> 'a -> Result<'b, string>) (items: 'a list) =
        items
        |> List.indexed
        |> traverse (fun (index, item) -> decode (atIndex (at path name) index) item)

    let nonBlankCursor (path: string) (name: string) (cursor: string option) =
        match cursor with
        | Some value when String.IsNullOrWhiteSpace value -> Error(at path name + " must not be empty.")
        | _ -> Ok cursor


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

/// Shape of a `sessions` request. Field names are the JSON member names.
module SessionsWire =
    type Query =
        { kind: string
          id: string
          query: string option
          session_id: string option
          directory: string option
          state: string option
          include_ended: bool option
          attention_only: bool option
          cursor: string option
          page_size: int64 option }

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

    let decode (root: JsonElement) : Result<SessionsQuery, string> =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<SessionsWire.Query> root

            let! pageSize =
                wire.page_size
                |> traverseOption (fun count ->
                    if count < 1L || count > 100L then
                        Error "$.page_size must be between 1 and 100."
                    else
                        Ok(int count))

            return
                { session_id = wire.session_id
                  query = wire.query
                  directory = wire.directory
                  state = wire.state |> Option.map SessionRunState.ofKey
                  include_ended = defaultArg wire.include_ended false
                  attention_only = defaultArg wire.attention_only false
                  cursor = wire.cursor
                  page_size = pageSize }
        }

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

        root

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

/// Shape of a retained history item. Older messages omit most members, so only `id` is required
/// and the others are `JsonElement` members that accept absent and null.
module HistoryItemWire =
    type Part =
        { kind: string
          text: JsonElement
          digest: JsonElement
          media_type: JsonElement
          byte_length: JsonElement
          preview: JsonElement }

    type Item =
        { id: string
          record: JsonElement
          session: JsonElement
          sequence: JsonElement
          recorded_at_ms: JsonElement
          kind: JsonElement
          label: JsonElement
          tool: JsonElement
          text: JsonElement
          state: JsonElement
          call: JsonElement
          turn: JsonElement
          source: JsonElement
          parts: JsonElement
          part_count: JsonElement
          arguments: JsonElement
          metadata: JsonElement
          availability: JsonElement }

module HistoryItem =
    open ReplyChecks

    let private decodePart (path: string) (wire: HistoryItemWire.Part) =
        result {
            let! text = tolerant<string> path "text" wire.text
            let! digest = tolerant<string> path "digest" wire.digest
            let! mediaType = tolerant<string> path "media_type" wire.media_type
            let! byteLength = tolerant<int64> path "byte_length" wire.byte_length
            let! preview = tolerant<string> path "preview" wire.preview

            return
                { kind = ContentPartKind.ofKey wire.kind
                  text = text
                  digest = digest
                  media_type = mediaType
                  byte_length = byteLength
                  preview = preview }
        }

    let private parts (path: string) (wire: HistoryItemWire.Item) =
        result {
            match! tolerant<HistoryItemWire.Part list> path "parts" wire.parts with
            | None -> return []
            | Some parts -> return! traverseAt path "parts" decodePart parts
        }

    let private record (path: string) (wire: HistoryItemWire.Item) =
        result {
            match! tolerant<string> path "record" wire.record with
            | None -> return None
            | Some value ->
                let! id = recordId path "record" value
                return Some id
        }

    let private metadata (wire: HistoryItemWire.Item) =
        match wire.metadata.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> None
        | _ -> Some(wire.metadata.Clone())

    let private decodeItem (path: string) (wire: HistoryItemWire.Item) =
        result {
            let! record = record path wire
            let! parts = parts path wire
            let! session = tolerant<string> path "session" wire.session
            let! sequence = tolerant<int64> path "sequence" wire.sequence
            let! recordedAt = tolerant<int64> path "recorded_at_ms" wire.recorded_at_ms
            let! kind = tolerant<string> path "kind" wire.kind
            let! label = tolerant<string> path "label" wire.label
            let! tool = tolerant<string> path "tool" wire.tool
            let! text = tolerant<string> path "text" wire.text
            let! state = tolerant<string> path "state" wire.state
            let! call = tolerant<string> path "call" wire.call
            let! turn = tolerant<string> path "turn" wire.turn
            let! source = tolerant<string> path "source" wire.source
            let! partCount = tolerant<int> path "part_count" wire.part_count
            let! arguments = tolerant<string> path "arguments" wire.arguments
            let! availability = tolerant<string> path "availability" wire.availability

            return
                { id = wire.id
                  record = record
                  session = defaultArg session ""
                  sequence = defaultArg sequence 0L
                  recorded_at_ms = defaultArg recordedAt 0L
                  kind = ItemKind.ofKey (defaultArg kind "")
                  label = defaultArg label ""
                  tool = tool
                  text = text
                  state = state |> Option.map ItemState.ofKey
                  call = call
                  turn = turn
                  source = source
                  parts = parts
                  part_count = defaultArg partCount parts.Length
                  arguments = arguments
                  metadata = metadata wire
                  availability = ContentAvailability.ofKey (defaultArg availability "") }
        }

    /// Decodes one item. Error paths start at `path`.
    let decodeAt (path: string) (element: JsonElement) =
        wire<HistoryItemWire.Item> path element |> Result.bind (decodeItem path)

    let decode (element: JsonElement) = decodeAt "$" element

/// A complete goal definition submitted by a client.
type GoalDefinitionRequest = { objective: string }

type GoalRequest =
    { session: string
      expected_revision: int64
      definition: GoalDefinitionRequest option }

/// Shape of a `goal` control request. `clear` is a `JsonElement` so that any written value is rejected.
module GoalWire =
    type Request =
        { kind: string
          id: string
          control: string
          session: string
          expected_revision: int64
          objective: string option
          clear: JsonElement }

module GoalRequest =
    let private definition (wire: GoalWire.Request) =
        match wire.clear.ValueKind, wire.objective with
        | JsonValueKind.Undefined, Some objective -> Ok(Some { objective = objective })
        | JsonValueKind.Undefined, None -> Error "$.objective is required."
        | JsonValueKind.True, None -> Ok None
        | _ -> Error "$.clear requires clear:true and no definition fields."

    let decode (root: JsonElement) : Result<GoalRequest, string> =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<GoalWire.Request> root
            do! check (wire.expected_revision >= 0L) "$.expected_revision must be a nonnegative integer."
            let! definition = definition wire

            return
                { session = wire.session
                  expected_revision = wire.expected_revision
                  definition = definition }
        }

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
    | InputDraft of RecordId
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

    let private record path value =
        let prefix, rest = split value

        match prefix with
        | "stream"
        | "reply" ->
            let identity = rest.Split(':', 2)[0]

            if RequestChecks.isBlank identity then
                Error(path + " identity is malformed.")
            else
                Ok("observation:" + identity)
        | _ -> Ok value

    let private recordId path value =
        RequestChecks.nonBlank path value |> Result.map RecordId.create

    let recordIdentity path value =
        record path value |> Result.bind (recordId path)

    let anchorIdentity path value =
        result {
            let! value = record path value
            let prefix, rest = split value

            match prefix with
            | "input"
            | "control"
            | "call"
            | "observation" ->
                do! check (not (RequestChecks.isBlank rest)) (path + " identity is malformed.")
                return! recordId path rest
            | _ -> return! recordId path value
        }

/// Shapes of the `history` requests, one per view. Field names are the JSON member names.
module HistoryWire =
    type InputDraft =
        { kind: string
          id: string
          view: string
          session_id: string
          record: string }

    type ContentBytes =
        { kind: string
          id: string
          view: string
          session_id: string
          digest: string
          offset: int64 option
          maximum_bytes: int64 option }

    type RecordText =
        { kind: string
          id: string
          view: string
          session_id: string
          record: string
          entry: string option
          field: string option
          offset: int64 option
          maximum_bytes: int64 option }

    type Conversation =
        { kind: string
          id: string
          view: string
          session_id: string
          query: string option
          around: string option
          record: string option
          cursor: string option
          after: int64 option
          through: int64 option
          page_size: int64 option }

module HistoryRead =
    let private range (offset: int64 option) (maximumBytes: int64 option) =
        result {
            let! offset = RequestChecks.nonnegative "$.offset" offset
            let! maximum = RequestChecks.size "$.maximum_bytes" 16_384 16_384 maximumBytes

            return
                { offset = defaultArg offset 0L
                  maximumBytes = maximum }
        }

    let private session (value: string) =
        RequestChecks.nonBlank "$.session_id" value

    let private inputDraft root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<HistoryWire.InputDraft> root
            let! session = session wire.session_id
            let! record = LegacyHistoryIdentity.recordIdentity "$.record" wire.record

            return
                { session = session
                  view = HistoryReadView.InputDraft record }
        }

    let private contentBytes root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<HistoryWire.ContentBytes> root
            let! session = session wire.session_id
            let! range = range wire.offset wire.maximum_bytes

            return
                { session = session
                  view = HistoryReadView.ContentBytes(wire.digest, range) }
        }

    let private recordText root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<HistoryWire.RecordText> root
            let! session = session wire.session_id
            let! record = LegacyHistoryIdentity.recordIdentity "$.record" wire.record
            let! range = range wire.offset wire.maximum_bytes

            let! field =
                match wire.field with
                | None -> Ok RecordField.Text
                | Some key -> RecordField.tryOfKey key |> Result.mapError (fun reason -> "$.field " + reason)

            return
                { session = session
                  view = HistoryReadView.RecordText(record, wire.entry, field, range) }
        }

    let private conversation root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<HistoryWire.Conversation> root
            let! session = session wire.session_id
            let! around = wire.around |> traverseOption (LegacyHistoryIdentity.anchorIdentity "$.around")
            let! record = wire.record |> traverseOption (LegacyHistoryIdentity.anchorIdentity "$.record")
            let! after = RequestChecks.nonnegative "$.after" wire.after
            let! through = RequestChecks.nonnegative "$.through" wire.through
            let! pageSize = RequestChecks.size "$.page_size" 20 32 wire.page_size

            return
                { session = session
                  view =
                    HistoryReadView.Conversation
                        { query = wire.query
                          around = around
                          record = record
                          cursor = wire.cursor
                          after = after
                          through = through
                          pageSize = pageSize } }
        }

    let decode (root: JsonElement) : Result<HistoryRead, string> =
        Galatea.Runtime.StrictJson.decodeTaggedElement
            "view"
            [ "input_draft", inputDraft
              "content_bytes", contentBytes
              "record_text", recordText
              "conversation", conversation ]
            root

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
        | HistoryReadView.InputDraft record ->
            text "view" "input_draft"
            text "record" record.value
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

        root

type BindingRequest =
    { model: string option
      reasoning_effort: string option option
      workdir: string option
      tools: string list option }

module BindingRequest =
    let empty =
        { model = None
          reasoning_effort = None
          workdir = None
          tools = None }

[<RequireQualifiedAccess>]
type ControlRequest =
    | Pause of session: string
    | Resume of session: string
    | Cancel of session: string
    | Close of session: string
    | Compact of session: string
    | WithdrawInput of session: string * input: string
    | Rewind of session: string * beforeInput: string
    | Fork of session: string * selector: string * beforeInput: string option
    | Budget of session: string * tokens: int64
    | Bind of session: string * change: BindingRequest
    | Goal of GoalRequest

/// Shapes of the `control` requests, one per operation shape. Field names are the JSON member names.
module ControlWire =
    type Session =
        { kind: string
          id: string
          control: string
          session: string }

    type Input =
        { kind: string
          id: string
          control: string
          session: string
          input_id: string }

    type Rewind =
        { kind: string
          id: string
          control: string
          session: string
          before_input: string }

    type Fork =
        { kind: string
          id: string
          control: string
          session: string
          selector: string
          before_input: string option }

    type Budget =
        { kind: string
          id: string
          control: string
          session: string
          tokens: int64 }

    /// `reasoning_effort` keeps three states: absent keeps the binding, null clears it, text sets it.
    type Bind =
        { kind: string
          id: string
          control: string
          session: string
          model: string option
          reasoning_effort: JsonElement
          workdir: string option
          tools: string list option }

module ControlRequest =
    let private simple (make: string -> ControlRequest) root =
        Galatea.Runtime.StrictJson.decodeElement<ControlWire.Session> root
        |> Result.map (fun wire -> make wire.session)

    let private withdraw root =
        Galatea.Runtime.StrictJson.decodeElement<ControlWire.Input> root
        |> Result.map (fun wire -> ControlRequest.WithdrawInput(wire.session, wire.input_id))

    let private rewind root =
        Galatea.Runtime.StrictJson.decodeElement<ControlWire.Rewind> root
        |> Result.map (fun wire -> ControlRequest.Rewind(wire.session, wire.before_input))

    let private fork root =
        Galatea.Runtime.StrictJson.decodeElement<ControlWire.Fork> root
        |> Result.map (fun wire -> ControlRequest.Fork(wire.session, wire.selector, wire.before_input))

    let private budget root =
        Galatea.Runtime.StrictJson.decodeElement<ControlWire.Budget> root
        |> Result.map (fun wire -> ControlRequest.Budget(wire.session, wire.tokens))

    let private bind root =
        result {
            let! wire = Galatea.Runtime.StrictJson.decodeElement<ControlWire.Bind> root

            let! effort =
                match wire.reasoning_effort.ValueKind with
                | JsonValueKind.Undefined -> Ok None
                | JsonValueKind.Null -> Ok(Some None)
                | _ ->
                    RequestChecks.optionalText "$.reasoning_effort" wire.reasoning_effort
                    |> Result.map Some

            return
                ControlRequest.Bind(
                    wire.session,
                    { model = wire.model
                      reasoning_effort = effort
                      workdir = wire.workdir
                      tools = wire.tools }
                )
        }

    let decode (root: JsonElement) : Result<ControlRequest, string> =
        Galatea.Runtime.StrictJson.decodeTaggedElement
            "control"
            [ "pause", simple ControlRequest.Pause
              "resume", simple ControlRequest.Resume
              "cancel", simple ControlRequest.Cancel
              "close", simple ControlRequest.Close
              "compact", simple ControlRequest.Compact
              "withdraw_input", withdraw
              "rewind", rewind
              "fork", fork
              "budget", budget
              "bind", bind
              "goal", GoalRequest.decode >> Result.map ControlRequest.Goal ]
            root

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
        | ControlRequest.Goal goal ->
            operation "goal" goal.session
            root["expected_revision"] <- JsonValue.Create goal.expected_revision

            match goal.definition with
            | None -> root["clear"] <- JsonValue.Create true
            | Some definition -> text "objective" definition.objective
        | ControlRequest.Pause session -> operation "pause" session
        | ControlRequest.Resume session -> operation "resume" session
        | ControlRequest.Cancel session -> operation "cancel" session
        | ControlRequest.Close session -> operation "close" session
        | ControlRequest.Compact session -> operation "compact" session
        | ControlRequest.WithdrawInput(session, input) ->
            operation "withdraw_input" session
            text "input_id" input
        | ControlRequest.Rewind(session, before) ->
            operation "rewind" session
            text "before_input" before
        | ControlRequest.Fork(session, selector, before) ->
            operation "fork" session
            text "selector" selector
            optional "before_input" before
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

        root
