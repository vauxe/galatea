namespace Galatea.Protocol

open System
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Checks shared by the client request decoders. Every error starts with its JSON path.
module internal RequestChecks =
    let private strictUtf8 = UTF8Encoding(false, true)

    /// The UTF-8 length of text, or None when the text holds an unpaired surrogate.
    let utf8Length (text: string) =
        try
            Some(strictUtf8.GetByteCount text)
        with :? EncoderFallbackException ->
            None

    let parseLine maximumBytes invalidText tooLarge (line: string) =
        let size =
            if int64 line.Length * 4L > int64 maximumBytes then
                match utf8Length line with
                | None -> Error invalidText
                | Some length when length > maximumBytes -> Error tooLarge
                | Some _ -> Ok()
            else
                Ok()

        size
        |> Result.bind (fun () ->
            try
                Ok(JsonDocument.Parse line)
            with
            | :? ArgumentException -> Error invalidText
            | :? JsonException as failure -> Error failure.Message)

    let isBlank (value: string) = String.IsNullOrWhiteSpace value

    let identity (path: string) (value: string) =
        match utf8Length value with
        | Some length when length <= 256 && not (isBlank value) -> Ok value
        | _ -> Error(path + " must be nonempty and at most 256 UTF-8 bytes.")

    let nonBlank (path: string) (value: string) =
        check (not (isBlank value)) (path + " must be nonempty.")
        |> Result.map (fun () -> value)

    let boundedText path maximum text =
        if
            not (isBlank text)
            && (utf8Length text |> Option.exists (fun length -> length <= maximum))
        then
            Ok text
        else
            Error $"%s{path} must be nonempty and at most %d{maximum} UTF-8 bytes."

    let instructionText path text =
        check
            (utf8Length text
             |> Option.exists (fun length -> length <= ClientLimits.maxInstructionsUtf8Bytes))
            (path + " must be valid UTF-8 and at most 64 KiB.")

    let instructions value =
        traverseOption (instructionText "$.instructions") value

    let modelOptions provider model effort =
        result {
            let! _ = provider |> traverseOption (identity "$.provider")
            let! _ = model |> traverseOption (identity "$.model")
            let! _ = effort |> traverseOption (identity "$.reasoning_effort")
            return ()
        }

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

    /// Reads a member that may be absent, null, or text. A text member that accepts null as absent
    /// is a `JsonElement` in its wire shape, because `StrictJson` rejects null on `option` members.
    let optionalText (path: string) (element: JsonElement) =
        match element.ValueKind with
        | JsonValueKind.Undefined
        | JsonValueKind.Null -> Ok None
        | JsonValueKind.String ->
            StrictJson.text element
            |> ofOption (path + " must be valid text.")
            |> Result.map Some
        | _ -> Error(path + " must be text or null.")


[<RequireQualifiedAccess; JsonConverter(typeof<WireValueConverter>)>]
type HostTaskState =
    | Pending
    | Running
    | WaitingForPermission
    | WaitingForAnswer

    member this.key =
        match this with
        | HostTaskState.Pending -> "pending"
        | HostTaskState.Running -> "running"
        | HostTaskState.WaitingForPermission -> "waiting_for_permission"
        | HostTaskState.WaitingForAnswer -> "waiting_for_answer"

    interface IWireValue<HostTaskState> with
        member this.key = this.key

        static member parse value =
            match value with
            | "pending" -> Ok HostTaskState.Pending
            | "running" -> Ok HostTaskState.Running
            | "waiting_for_permission" -> Ok HostTaskState.WaitingForPermission
            | "waiting_for_answer" -> Ok HostTaskState.WaitingForAnswer
            | _ -> Error "is not a known HostTaskState."

type HostTaskStatus =
    { task_id: string
      name: string
      state: HostTaskState
      elapsed_ms: int64 option }

type HostSessionStatus =
    { session: string
      selector: string
      parent: string option
      title: string option
      workdir: string
      model: string
      state: SessionRunState
      stepping: bool
      turn_steps: int
      consecutive_tool_failures: int
      tokens_charged: int64
      budget_limit: int64 option
      last_activity: int64
      tasks: HostTaskStatus list }

type HostStatusSnapshot =
    { instance: string
      pid: int
      uptime_ms: int64
      connected_clients: int
      db_bytes: int64
      wal_bytes: int64
      sessions_dir_bytes: int64
      leaf_tasks_running: int
      leaf_tasks_pending: int
      leaf_tasks_limit: int
      sessions: HostSessionStatus list }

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
            let! wire = StrictJson.decodeElement<SessionsWire.Query> root

            let! pageSize =
                wire.page_size
                |> traverseOption (fun count ->
                    if count < 1L || count > 100L then
                        Error "$.page_size must be between 1 and 100."
                    else
                        Ok(int count))

            let! state =
                wire.state
                |> traverseOption (fun value ->
                    SessionRunState.tryOfKey value
                    |> ofOption "$.state is not a known Session state.")

            return
                { session_id = wire.session_id
                  query = wire.query
                  directory = wire.directory
                  state = state
                  include_ended = defaultArg wire.include_ended false
                  attention_only = defaultArg wire.attention_only false
                  cursor = wire.cursor
                  page_size = pageSize }
        }

    let encode id (query: SessionsQuery) =
        let wire: SessionsWire.Query =
            { kind = "sessions"
              id = id
              query = query.query
              session_id = query.session_id
              directory = query.directory
              state = query.state |> Option.map _.key
              include_ended = if query.include_ended then Some true else None
              attention_only = if query.attention_only then Some true else None
              cursor = query.cursor
              page_size = query.page_size |> Option.map int64 }

        HostJson.serialize wire

type ToolSummary =
    { action: string
      subject: string option
      outcome: string option }

/// Byte ranges and history queries are decoded before client or backend state handling.
type HistoryRange = { offset: int64; maximumBytes: int }

type ConversationQuery =
    { query: string option
      around: RecordId option
      cursor: string option
      after: int64 option
      pageSize: int }

module ConversationQuery =
    let empty =
        { query = None
          around = None
          cursor = None
          after = None
          pageSize = 20 }

[<RequireQualifiedAccess>]
type HistoryReadView =
    | RequestPreview of offset: int
    | InputDraft of RecordId
    | Context
    | RecordText of record: RecordId * field: RecordField * range: HistoryRange
    | Conversation of ConversationQuery

type HistoryRead =
    { session: string
      view: HistoryReadView }

/// Shapes of the `history` requests, one per view. Field names are the JSON member names.
module HistoryWire =
    type RequestPreview =
        { kind: string
          id: string
          view: string
          session_id: string
          offset: int }

    type Context =
        { kind: string
          id: string
          view: string
          session_id: string }

    type InputDraft =
        { kind: string
          id: string
          view: string
          session_id: string
          record: string }

    type RecordText =
        { kind: string
          id: string
          view: string
          session_id: string
          record: string
          field: RecordField option
          offset: int64 option
          maximum_bytes: int64 option }

    type Conversation =
        { kind: string
          id: string
          view: string
          session_id: string
          query: string option
          around: string option
          cursor: string option
          after: int64 option
          page_size: int64 option }

module HistoryRead =
    let private recordId path value =
        RequestChecks.nonBlank path value |> Result.map RecordId.create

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

    let private requestPreview root =
        result {
            let! wire = StrictJson.decodeElement<HistoryWire.RequestPreview> root
            let! session = session wire.session_id
            do! check (wire.offset >= 0) "$.offset must be nonnegative."

            return
                { session = session
                  view = HistoryReadView.RequestPreview wire.offset }
        }

    let private inputDraft root =
        result {
            let! wire = StrictJson.decodeElement<HistoryWire.InputDraft> root
            let! session = session wire.session_id
            let! record = recordId "$.record" wire.record

            return
                { session = session
                  view = HistoryReadView.InputDraft record }
        }

    let private context root =
        result {
            let! wire = StrictJson.decodeElement<HistoryWire.Context> root
            let! session = session wire.session_id

            return
                { session = session
                  view = HistoryReadView.Context }
        }

    let private recordText root =
        result {
            let! wire = StrictJson.decodeElement<HistoryWire.RecordText> root
            let! session = session wire.session_id
            let! record = recordId "$.record" wire.record
            let! range = range wire.offset wire.maximum_bytes

            return
                { session = session
                  view = HistoryReadView.RecordText(record, defaultArg wire.field RecordField.Text, range) }
        }

    let private conversation root =
        result {
            let! wire = StrictJson.decodeElement<HistoryWire.Conversation> root
            let! session = session wire.session_id
            let! around = wire.around |> traverseOption (recordId "$.around")
            let! after = RequestChecks.nonnegative "$.after" wire.after
            let! pageSize = RequestChecks.size "$.page_size" 20 32 wire.page_size

            return
                { session = session
                  view =
                    HistoryReadView.Conversation
                        { query = wire.query
                          around = around
                          cursor = wire.cursor
                          after = after
                          pageSize = pageSize } }
        }

    let decode (root: JsonElement) : Result<HistoryRead, string> =
        StrictJson.decodeTaggedElement
            "view"
            [ "input_draft", inputDraft
              "context", context
              "request_preview", requestPreview
              "record_text", recordText
              "conversation", conversation ]
            root

    let encode id (request: HistoryRead) =
        let kind = "history"
        let session = request.session

        match request.view with
        | HistoryReadView.RequestPreview offset ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  view = "request_preview"
                  session_id = session
                  offset = offset }
                : HistoryWire.RequestPreview
            )
        | HistoryReadView.Context ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  view = "context"
                  session_id = session }
                : HistoryWire.Context
            )
        | HistoryReadView.InputDraft record ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  view = "input_draft"
                  session_id = session
                  record = record.value }
                : HistoryWire.InputDraft
            )
        | HistoryReadView.RecordText(record, field, range) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  view = "record_text"
                  session_id = session
                  record = record.value
                  field = Some field
                  offset = Some range.offset
                  maximum_bytes = Some(int64 range.maximumBytes) }
                : HistoryWire.RecordText
            )
        | HistoryReadView.Conversation query ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  view = "conversation"
                  session_id = session
                  query = query.query
                  around = query.around |> Option.map _.value
                  cursor = query.cursor
                  after = query.after
                  page_size = Some(int64 query.pageSize) }
                : HistoryWire.Conversation
            )

type BindingRequest =
    { provider: string option
      model: string option
      reasoning_effort: string option option
      workdir: string option
      tools: string list option
      permission_mode: SessionPermissionMode option }

module BindingRequest =
    let empty =
        { provider = None
          model = None
          reasoning_effort = None
          workdir = None
          tools = None
          permission_mode = None }

[<RequireQualifiedAccess>]
type ControlRequest =
    | Cancel of session: string
    | Close of session: string
    | Compact of session: string * focus: string option
    | Rewind of session: string * beforeInput: string
    | Fork of session: string * selector: string * beforeInput: string option
    | Budget of session: string * tokens: int64
    | Bind of session: string * change: BindingRequest

/// Shapes of the `control` requests, one per operation shape. Field names are the JSON member names.
module ControlWire =
    type Session =
        { kind: string
          id: string
          control: string
          session: string }

    type Compact =
        { kind: string
          id: string
          control: string
          session: string
          focus: string option }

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
          provider: string option
          model: string option
          [<JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)>]
          reasoning_effort: JsonElement
          workdir: string option
          tools: string list option
          permission_mode: SessionPermissionMode option }

module ControlRequest =
    let private simple (make: string -> ControlRequest) root =
        StrictJson.decodeElement<ControlWire.Session> root
        |> Result.map (fun wire -> make wire.session)

    let private bind root =
        result {
            let! wire = StrictJson.decodeElement<ControlWire.Bind> root

            let! effort =
                match wire.reasoning_effort.ValueKind with
                | JsonValueKind.Undefined -> Ok None
                | JsonValueKind.Null -> Ok(Some None)
                | _ ->
                    RequestChecks.optionalText "$.reasoning_effort" wire.reasoning_effort
                    |> Result.map Some

            do! RequestChecks.modelOptions wire.provider wire.model (Option.flatten effort)

            return
                ControlRequest.Bind(
                    wire.session,
                    { provider = wire.provider
                      model = wire.model
                      reasoning_effort = effort
                      workdir = wire.workdir
                      tools = wire.tools
                      permission_mode = wire.permission_mode }
                )
        }

    let decode (root: JsonElement) : Result<ControlRequest, string> =
        StrictJson.decodeTaggedElement
            "control"
            [ "cancel", simple ControlRequest.Cancel
              "close", simple ControlRequest.Close
              "compact",
              (fun root ->
                  result {
                      let! wire = StrictJson.decodeElement<ControlWire.Compact> root

                      let! focus =
                          wire.focus
                          |> traverseOption (RequestChecks.boundedText "$.focus" ClientLimits.maxFocusUtf8Bytes)

                      return ControlRequest.Compact(wire.session, focus)
                  })
              "rewind",
              (fun r ->
                  StrictJson.decodeElement<ControlWire.Rewind> r
                  |> Result.map (fun w -> ControlRequest.Rewind(w.session, w.before_input)))
              "fork",
              (fun r ->
                  StrictJson.decodeElement<ControlWire.Fork> r
                  |> Result.map (fun w -> ControlRequest.Fork(w.session, w.selector, w.before_input)))
              "budget",
              (fun r ->
                  StrictJson.decodeElement<ControlWire.Budget> r
                  |> Result.map (fun w -> ControlRequest.Budget(w.session, w.tokens)))
              "bind", bind ]
            root

    let encode id control =
        let kind = "control"

        let simple name session =
            HostJson.serialize (
                { kind = kind
                  id = id
                  control = name
                  session = session }
                : ControlWire.Session
            )

        match control with
        | ControlRequest.Cancel session -> simple "cancel" session
        | ControlRequest.Close session -> simple "close" session
        | ControlRequest.Compact(session, focus) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  control = "compact"
                  session = session
                  focus = focus }
                : ControlWire.Compact
            )
        | ControlRequest.Rewind(session, before) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  control = "rewind"
                  session = session
                  before_input = before }
                : ControlWire.Rewind
            )
        | ControlRequest.Fork(session, selector, before) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  control = "fork"
                  session = session
                  selector = selector
                  before_input = before }
                : ControlWire.Fork
            )
        | ControlRequest.Budget(session, tokens) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  control = "budget"
                  session = session
                  tokens = tokens }
                : ControlWire.Budget
            )
        | ControlRequest.Bind(session, change) ->
            HostJson.serialize (
                { kind = kind
                  id = id
                  control = "bind"
                  session = session
                  provider = change.provider
                  model = change.model
                  reasoning_effort =
                    change.reasoning_effort
                    |> Option.map HostJson.serializeToElement
                    |> Option.defaultValue Unchecked.defaultof<JsonElement>
                  workdir = change.workdir
                  tools = change.tools
                  permission_mode = change.permission_mode }
                : ControlWire.Bind
            )
