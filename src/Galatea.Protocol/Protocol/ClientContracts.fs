namespace Galatea.Protocol

open System
open System.Text
open System.Buffers
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Checks shared by the client request decoders. Every error starts with its JSON path.
module internal RequestChecks =
    /// The UTF-8 length of text, or None when the text holds an unpaired surrogate.
    let utf8Length (text: string) =
        try
            Some(Utf8.byteCount text)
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

    let worktreeId path (id: string) =
        let invalid c =
            Char.IsWhiteSpace c || Char.IsControl c || c = '/' || c = '\\'

        if
            String.IsNullOrEmpty id
            || id = "."
            || id = ".."
            || Seq.exists invalid id
            || not (utf8Length id |> Option.exists (fun length -> length <= 128))
        then
            Error(
                path
                + " must be a worktree identifier of at most 128 UTF-8 bytes without whitespace, controls or path separators."
            )
        else
            Ok id

    let profileNamePattern = @"^[a-z0-9][a-z0-9_-]{0,63}(?![\s\S])"

    let private profileCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_-".AsSpan())

    let profileName path (value: string) =
        check
            (not (String.IsNullOrEmpty value)
             && value.Length <= 64
             && value[0] <> '_'
             && value[0] <> '-'
             && not (value.AsSpan().ContainsAnyExcept profileCharacters)
             && value <> "all")
            (path + " must be a 1–64 character lowercase ASCII identifier and cannot be all.")
        |> Result.map (fun () -> value)

    let toolNames path values =
        values
        |> traverseOption (fun names ->
            result {
                do! check (List.length names <= ClientLimits.maxToolNames) (path + " has too many entries.")

                for name in names do
                    let! _ = identity (path + " entry") name
                    ()

                do! check (Set.count (Set.ofList names) = List.length names) (path + " has duplicate entries.")
            })
        |> Result.map ignore

    let nonBlank (path: string) (value: string) =
        check (not (isBlank value)) (path + " must be nonempty.")
        |> Result.map (fun () -> value)

    let answer session question text =
        result {
            let! _ = identity "$.session_id" session
            let! _ = identity "$.question_id" question

            let fits =
                utf8Length text
                |> Option.exists (fun length -> int64 length <= ClientLimits.maxMessageUtf8Bytes)

            do! check (not (isBlank text) && fits) "$.text must be nonempty and fit the message limit."
        }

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

[<RequireQualifiedAccess>]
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


type HostTaskStatus =
    {
        task_id: string
        name: string
        state: HostTaskState
        elapsed_ms: int64 option
    }

type HostSessionStatus =
    {
        session: string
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
        tasks: HostTaskStatus list
    }

type HostStatusSnapshot =
    {
        instance: string
        pid: int
        uptime_ms: int64
        connected_clients: int
        db_bytes: int64
        wal_bytes: int64
        sessions_dir_bytes: int64 option
        leaf_tasks_running: int
        leaf_tasks_pending: int
        leaf_tasks_limit: int
        cursor: string option
        sessions: HostSessionStatus list
    }

module HostStatusSnapshot =
    /// Preserve wire order and coalesce task chunks under their canonical Session.
    let merge (pages: HostStatusSnapshot seq) =
        let pages = Seq.toList pages

        let latest =
            pages
            |> List.tryLast
            |> Option.defaultWith (fun () -> invalidArg (nameof pages) "At least one host status page is required.")

        let sessions =
            pages
            |> Seq.collect _.sessions
            |> Seq.groupBy _.session
            |> Seq.map (fun (_, chunks) ->
                let latest = Seq.last chunks

                { latest with
                    tasks = chunks |> Seq.collect _.tasks |> Seq.distinctBy _.task_id |> Seq.toList
                })
            |> Seq.toList

        { latest with
            sessions = sessions
            sessions_dir_bytes = pages |> List.tryPick _.sessions_dir_bytes
        }

/// Stable filters for an authorized, paged Session listing.
type SessionsQuery =
    {
        session_id: string option
        query: string option
        directory: string option
        state: SessionRunState option
        include_ended: bool
        attention_only: bool
        cursor: string option
        page_size: int option
    }

module SessionsQuery =
    let empty =
        {
            session_id = None
            query = None
            directory = None
            state = None
            include_ended = false
            attention_only = false
            cursor = None
            page_size = None
        }

    let normalize (query: SessionsQuery) =
        { query with
            query = Option.filter ((<>) "") query.query
        }

    let validate (query: SessionsQuery) =
        result {
            do!
                check
                    (query.page_size |> Option.forall (fun count -> count >= 1 && count <= 100))
                    "$.page_size must be between 1 and 100."

            return normalize query
        }


type ToolSummary =
    {
        action: string
        subject: string option
        outcome: string option
    }

/// Byte ranges and history queries are decoded before client or backend state handling.
type HistoryRange = { offset: int64; maximumBytes: int }

module internal HistoryRange =
    let minBytes = 4
    let maxBytes = 16_384

    let valid offset maximum =
        offset >= 0L && maximum >= minBytes && maximum <= maxBytes

type ConversationQuery =
    {
        query: string option
        around: RecordId option
        cursor: string option
        after: int64 option
        pageSize: int
    }

module ConversationQuery =
    let empty =
        {
            query = None
            around = None
            cursor = None
            after = None
            pageSize = 20
        }

[<RequireQualifiedAccess>]
type HistoryReadView =
    | InputDraft of RecordId
    | Context
    | RequestPreview of offset: int
    | RecordText of record: RecordId * field: RecordField * range: HistoryRange
    | Conversation of ConversationQuery

type HistoryRead =
    {
        session: string
        view: HistoryReadView
    }

module HistoryRead =
    let validate (request: HistoryRead) =
        result {
            let! _ = RequestChecks.nonBlank "$.session_id" request.session

            match request.view with
            | HistoryReadView.RequestPreview offset -> do! check (offset >= 0) "$.offset must be nonnegative."
            | HistoryReadView.InputDraft record ->
                let! _ = RequestChecks.nonBlank "$.record" record.value
                ()
            | HistoryReadView.RecordText(record, _, range) ->
                let! _ = RequestChecks.nonBlank "$.record" record.value
                do! check (HistoryRange.valid range.offset range.maximumBytes) "Record text bounds are invalid."
            | HistoryReadView.Conversation query ->
                let! _ =
                    traverseOption
                        (fun (record: RecordId) -> RequestChecks.nonBlank "$.around" record.value)
                        query.around

                let! _ = RequestChecks.nonnegative "$.after" query.after
                let! _ = RequestChecks.size "$.page_size" 20 32 (Some(int64 query.pageSize))
                ()
            | HistoryReadView.Context -> ()

            return request
        }


[<RequireQualifiedAccess>]
type Change<'T> =
    | Keep
    | Clear
    | Set of 'T

module Change =
    let apply current =
        function
        | Change.Keep -> current
        | Change.Clear -> None
        | Change.Set value -> Some value

    let replace =
        function
        | None -> Change.Clear
        | Some value -> Change.Set value

    let ofOverride =
        function
        | None -> Change.Keep
        | Some value -> replace value

    let toOverride =
        function
        | Change.Keep -> None
        | Change.Clear -> Some None
        | Change.Set value -> Some(Some value)

type BindingRequest =
    {
        provider: string option
        model: string option
        reasoning_effort: Change<string>
        workdir: string option
        tools: string list option
        permission_mode: SessionPermissionMode option
    }

module BindingRequest =
    let empty =
        {
            provider = None
            model = None
            reasoning_effort = Change.Keep
            workdir = None
            tools = None
            permission_mode = None
        }

    let internal validate change =
        RequestChecks.modelOptions change.provider change.model (Change.apply None change.reasoning_effort)

type IdleOverrides =
    {
        binding: BindingRequest option
        max_budget: int64 option
    }

[<RequireQualifiedAccess>]
type ControlRequest =
    | Cancel of session: string * input: string option
    | Close of session: string
    | Compact of session: string * focus: string option
    | Rewind of session: string * beforeInput: string
    | Fork of session: string * selector: string * beforeInput: string option
    | Budget of session: string * tokens: int64
    | Bind of session: string * change: BindingRequest

module ControlRequest =
    let validate request =
        result {
            match request with
            | ControlRequest.Cancel(_, input) ->
                let! _ = traverseOption (RequestChecks.identity "$.input") input
                ()
            | ControlRequest.Compact(_, focus) ->
                let! _ =
                    traverseOption (RequestChecks.boundedText "$.focus" ClientLimits.maxFocusUtf8Bytes) focus

                ()
            | ControlRequest.Bind(_, change) -> do! BindingRequest.validate change
            | _ -> ()

            return request
        }
