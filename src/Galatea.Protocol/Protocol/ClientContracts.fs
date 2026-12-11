namespace Galatea.Protocol

open System
open System.Buffers
open System.Text
open System.Text.Json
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

    let private parseDocument invalidText parse =
        try
            Ok(parse ())
        with
        | :? ArgumentException -> Error invalidText
        | :? JsonException as failure -> Error failure.Message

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
        |> Result.bind (fun () -> parseDocument invalidText (fun () -> JsonDocument.Parse line))

    let parseUtf8Line maximumBytes invalidText tooLarge (line: ReadOnlyMemory<byte>) =
        if line.Length > maximumBytes then
            Error tooLarge
        elif not (Unicode.Utf8.IsValid line.Span) then
            Error invalidText
        else
            parseDocument invalidText (fun () -> JsonDocument.Parse line)

    let isBlank (value: string) = String.IsNullOrWhiteSpace value

    let isBlankUtf8 (line: ReadOnlyMemory<byte>) =
        let bytes = line.Span
        let mutable offset = 0
        let mutable blank = true

        while blank && offset < bytes.Length do
            let status, rune, count = Rune.DecodeFromUtf8(bytes.Slice offset)
            blank <- status = OperationStatus.Done && Rune.IsWhiteSpace rune
            offset <- offset + count

        blank

    let identity (path: string) (value: string) =
        match utf8Length value with
        | Some length when length <= 256 && not (isBlank value) -> Ok value
        | _ -> Error(path + " must be nonempty and at most 256 UTF-8 bytes.")

    let profileName path value =
        ProfileName.tryCreate value
        |> Result.map _.value
        |> Result.mapError (fun reason -> path + " " + reason)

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
    let merge (first: HostStatusSnapshot, rest: HostStatusSnapshot seq) =
        let pages = first :: Seq.toList rest
        let latest = List.last pages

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
        query: string option
        include_ended: bool
        attention_only: bool
        cursor: string option
    }

module SessionsQuery =
    let empty =
        {
            query = None
            include_ended = false
            attention_only = false
            cursor = None
        }

    let normalize (query: SessionsQuery) =
        { query with
            query = Option.filter ((<>) "") query.query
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
    | RecordText of record: RecordId * field: RecordField * range: HistoryRange
    | Conversation of ConversationQuery

type HistoryRead =
    {
        session: string
        view: HistoryReadView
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

[<RequireQualifiedAccess>]
type SnapshotAccess =
    | ReadOnly
    | ReadWrite

    member this.key =
        match this with
        | SnapshotAccess.ReadOnly -> "read_only"
        | SnapshotAccess.ReadWrite -> "read_write"

type WorkspaceAccessDto = SnapshotAccess

type ExtraDirDto =
    {
        path: AbsolutePath
        access: WorkspaceAccessDto
    }

type BindingRequest =
    {
        provider: string option
        model: string option
        reasoning_effort: Change<string>
        workdir: AbsolutePath option
        tools: string list option
        permission_mode: SessionPermissionMode option
        extra_dirs: ExtraDirDto list option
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
            extra_dirs = None
        }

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
