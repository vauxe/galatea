namespace Galatea.App.Backend

open System
open System.Buffers
open System.Text.Json
open System.Globalization
open System.Security.Cryptography
open System.Text
open Galatea.Protocol
open Galatea.Agent
open Galatea.App
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Live presentation state of one backend. The service keeps it in a single cell and replaces it with
/// the results of the pure transitions below; durable facts stay in the store.
type internal Presentation =
    {
        /// The message each Session's streaming model step follows, from its first delta until its turn is stored.
        steps: Map<SessionId, MessageId option>
        /// The last snapshot published for each Session, so unchanged snapshots are skipped.
        presented: Map<SessionId, SessionDetail * SessionListEntry>
    }

/// What the shell read about one Session after a change.
type internal Observed =
    {
        summary: SessionSummaryRecord
        estimatedTokens: int64
        state: SessionState
        stepping: bool
    }

    member this.Snapshot(context) =
        BackendProjection.snapshot context this.state this.stepping this.summary this.estimatedTokens

module internal Presentation =
    let empty =
        {
            steps = Map.empty
            presented = Map.empty
        }

    let openSnapshots presentation =
        presentation.presented
        |> Map.values
        |> Seq.filter (fun (snapshot, _) -> snapshot.state <> SessionRunState.Closed)
        |> Seq.sortBy (fun (snapshot, row) -> -row.last_activity, snapshot.session)
        |> Seq.map (fun (_, row) -> ServerFrame.Event(HostEvent.SummaryUpdated row))
        |> List.ofSeq

    /// The Session an event concerns.
    let sessionOf =
        function
        | Event.Delta(id, _, _, _)
        | Event.Retry(id, _, _, _)
        | Event.SessionFault(id, _)
        | Event.TurnFinished(id, _)
        | Event.SessionChanged id -> id
        | Event.MessageAppended stored -> stored.message.session
        | Event.TaskChanged task
        | Event.PermissionRequested task -> task.session
        | Event.GroupUpdated _
        | Event.GroupMessage _
        | Event.GroupDelta _
        | Event.GroupDeleted _ -> invalidArg "event" "Expected a Session event."

    /// Whether presenting an event needs current Session facts.
    let observes event =
        match event with
        | Event.GroupUpdated _
        | Event.GroupMessage _
        | Event.GroupDelta _
        | Event.GroupDeleted _
        | Event.Delta _
        | Event.Retry _
        | Event.SessionFault _
        | Event.TurnFinished _ -> false
        | Event.MessageAppended _
        | Event.TaskChanged _
        | Event.PermissionRequested _
        | Event.SessionChanged _ -> true

    /// A snapshot notification when the Session changed since the last one published.
    let session context (observed: Observed) presentation =
        let snapshot = observed.Snapshot context
        let id = observed.summary.session.id

        let activity, priority =
            BackendProjection.activity observed.state observed.summary.unfinishedTasks

        let row =
            {
                snapshot = SessionSummary.ofDetail snapshot
                activity = UnicodeText.prefixUtf8Bytes (int64 SessionSummary.maxDisplayBytes) activity
                priority = priority
                last_activity = observed.summary.lastActivityAt.ToUnixTimeMilliseconds()
            }

        let snapshot =
            { snapshot with
                revision =
                    presentation.presented.TryFind id
                    |> Option.map (fst >> _.revision)
                    |> Option.defaultValue 0L
            }

        let entry = snapshot, row

        match presentation.presented.TryFind id with
        | Some prior when prior = entry -> [], presentation
        | prior ->
            [
                if prior |> Option.forall (snd >> ((<>) row)) then
                    ServerFrame.Event(HostEvent.SummaryUpdated row)
                if prior |> Option.forall (fun (previous, _) -> previous <> snapshot) then
                    ServerFrame.Event(HostEvent.Session snapshot)
            ],
            { presentation with
                presented = presentation.presented.Add(id, entry)
            }

    let private snapshotOf context (observed: Observed option) presentation =
        match observed with
        | Some observed -> session context observed presentation
        | None -> [], presentation

    let private close id presentation =
        { presentation with
            steps = presentation.steps.Remove id
        }

    let removeSessions ids presentation =
        (presentation, ids)
        ||> List.fold (fun current id ->
            {
                presented = current.presented.Remove id
                steps = current.steps.Remove id
            })

    /// The notifications for one core event, given the Session facts the shell observed after it.
    let event context fileLength (event: Event) (observed: Observed option) presentation =
        match event with
        | Event.Delta(id, anchor, reasoning, text) ->
            let after, presentation =
                match presentation.steps.TryFind id with
                | Some after -> after, presentation
                | None ->
                    anchor,
                    { presentation with
                        steps = presentation.steps.Add(id, anchor)
                    }

            [
                ServerFrame.Event(
                    HostEvent.Delta(
                        BackendProjection.sessionText id,
                        after |> Option.map BackendProjection.messageText,
                        reasoning,
                        text
                    )
                )
            ],
            presentation
        | Event.MessageAppended stored ->
            let record =
                ServerFrame.Event(HostEvent.Message(BackendProjection.messageRecord context fileLength stored))

            let message = stored.message

            let presentation =
                match message.body with
                | MessageBody.Assistant _
                | MessageBody.Summary _
                | MessageBody.Notice _ -> close message.session presentation
                | MessageBody.Input _
                | MessageBody.Result _ -> presentation

            let snapshot, presentation = snapshotOf context observed presentation
            record :: snapshot, presentation
        | Event.TaskChanged task
        | Event.PermissionRequested task ->
            let snapshot, presentation = snapshotOf context observed presentation

            ServerFrame.Event(HostEvent.Task(BackendProjection.taskRecord context task))
            :: snapshot,
            presentation
        | Event.SessionFault(id, reason) ->
            [
                ServerFrame.Problem
                    {
                        owner = ProblemOwner.Session(BackendProjection.sessionText id)
                        code = ProblemCode.Internal
                        text = reason
                    }
            ],
            presentation
        | Event.Retry(id, attempt, delay, reason) ->
            [
                ServerFrame.Problem
                    {
                        owner = ProblemOwner.Session(BackendProjection.sessionText id)
                        code = ProblemCode.Unavailable
                        text =
                            "Model request attempt "
                            + string<int> attempt
                            + " failed; retrying in "
                            + string<int>(int (Math.Ceiling delay.TotalSeconds))
                            + " s: "
                            + reason
                    }
            ],
            presentation
        | Event.TurnFinished(id, input) ->
            [
                ServerFrame.Event(
                    HostEvent.TurnFinished(BackendProjection.sessionText id, BackendProjection.messageText input)
                )
            ],
            presentation
        | Event.SessionChanged id ->
            let snapshot, presentation = snapshotOf context observed (close id presentation)
            snapshot, presentation
        | Event.GroupUpdated _
        | Event.GroupMessage _
        | Event.GroupDelta _
        | Event.GroupDeleted _ -> [], presentation

/// How a selector names a root Session.
module internal Selectors =
    /// A deterministic plain file name for a root selector.
    let session (selector: string) =
        SessionId(SessionTarget.ofSelector selector)

/// A client control on the core.
[<RequireQualifiedAccess>]
type internal ControlAction =
    /// Interrupt the current model step.
    | Stop of MessageId option
    | Close
    | Compact of string option
    | Rewind of before: string
    | Fork of selector: string * before: string option
    | Budget of int64 option
    | Bind of BindingRequest

module internal Controls =
    /// The Session a control names and its action, or the problem a removed or invalid control answers.
    let decide (request: ControlRequest) =
        match request with
        | ControlRequest.Cancel(session, input) -> Ok(session, ControlAction.Stop(Option.map MessageId input))
        | ControlRequest.Close session -> Ok(session, ControlAction.Close)
        | ControlRequest.Compact(session, focus) -> Ok(session, ControlAction.Compact focus)
        | ControlRequest.Rewind(session, before) -> Ok(session, ControlAction.Rewind before)
        | ControlRequest.Fork(session, selector, before) -> Ok(session, ControlAction.Fork(selector, before))
        | ControlRequest.Budget(_, tokens) when tokens < 0L -> Error "The budget must not be negative."
        | ControlRequest.Budget(session, tokens) ->
            Ok(session, ControlAction.Budget(if tokens = 0L then None else Some tokens))
        | ControlRequest.Bind(_, change) when change = BindingRequest.empty ->
            Error "bind requires an execution setting to change."
        | ControlRequest.Bind(session, change) ->
            RequestChecks.modelOptions change.provider change.model (Change.apply None change.reasoning_effort)
            |> Result.map (fun () -> session, ControlAction.Bind change)

    let private isUserInput (stored: StoredMessage) =
        match stored.message.body with
        | MessageBody.Input(Source.User, _) -> true
        | _ -> false

    let rewindTarget (view: SessionView) (before: string) =
        view.chain
        |> List.tryFind (fun stored ->
            not stored.queued
            && BackendProjection.messageText stored.message.id = before
            && isUserInput stored)
        |> Option.map (fun stored -> stored.message.parent)
        |> ofOption "The input is not on the active conversation path."

    /// The messages a fork keeps: the active chain before an input, or all of it.
    let forkMessages (view: SessionView) (before: string option) =
        let chain = view.chain |> List.map _.message

        match before with
        | None -> Ok chain
        | Some input ->
            chain
            |> List.tryFindIndex (fun message -> BackendProjection.messageText message.id = input)
            |> Option.map (fun index -> List.take index chain)
            |> ofOption "The input is not on the active conversation path."

    /// Settings after a binding change. `directory` is the resolved working directory of a changed workdir.
    let bind (toolNames: Set<string>) (change: BindingRequest) (directory: string option) =
        result {
            let! tools =
                match change.tools with
                | None -> Ok None
                | Some names ->
                    match names |> List.tryFind (fun name -> not (toolNames.Contains name)) with
                    | Some name -> Error("Unknown tool: " + name)
                    | None -> Ok(Some(Set.ofList names))

            return
                fun (settings: Settings) ->
                    { settings with
                        model = change.model |> Option.defaultValue settings.model
                        effort = Change.apply settings.effort change.reasoning_effort
                        workspace =
                            match directory, settings.workspace with
                            | None, current -> current
                            | Some path, Workspace.Dir(_, access) -> Workspace.Dir(path, access)
                            | Some path, _ -> Workspace.Dir(path, WorkspaceAccess.ReadWrite)
                        tools = tools |> Option.defaultValue settings.tools
                        mode =
                            change.permission_mode
                            |> Option.map PermissionModes.toCore
                            |> Option.defaultValue settings.mode
                    }
        }

/// How a permission answer settles a prompt.
[<RequireQualifiedAccess>]
type internal Approval =
    | Deny
    | Once
    /// Approve and save these allow rules in the user configuration.
    | Always of rules: string list
    /// The answer to an `ask_user` question.
    | Reply of text: string

module internal Answers =
    /// The waiting task a question names and how the answer settles it.
    let decide context session (tasks: TaskRecord list) (question: string) (reply: string) =
        result {
            let! task =
                tasks
                |> List.tryFind (fun task ->
                    TaskState.isWaiting task.state && BackendProjection.questionId task = question)
                |> ofOption "This question is no longer awaiting an answer."

            let reply = reply.Trim()

            let equals value =
                String.Equals(reply, value, StringComparison.OrdinalIgnoreCase)

            match task.state with
            | TaskState.WaitingForAnswer ->
                do! check (not (String.IsNullOrWhiteSpace reply)) "The answer must not be empty."
                return task.id, Approval.Reply reply
            | TaskState.WaitingForPermission directory when equals BackendProjection.alwaysAnswer ->
                let! rules =
                    BackendProjection.persistableRules context session task directory
                    |> ofOption "This call cannot be saved as a rule; approve it once instead."

                return task.id, Approval.Always rules
            | _ when equals BackendProjection.approveAnswer || equals "yes" -> return task.id, Approval.Once
            | _ when equals BackendProjection.denyAnswer || equals "no" -> return task.id, Approval.Deny
            | _ -> return! Error "Unrecognized permission answer."
        }

/// One Session in a listing, with the facts its filters read.
type internal SessionRow =
    {
        snapshot: SessionDetail
        activity: string
        priority: int64
        lastActivity: int64
        closed: bool
    }

module internal Listing =
    let row (snapshot: SessionDetail) state (summary: SessionSummaryRecord) =
        let activity, priority = BackendProjection.activity state summary.unfinishedTasks

        {
            snapshot = snapshot
            activity = activity
            priority = priority
            lastActivity = summary.lastActivityAt.ToUnixTimeMilliseconds()
            closed = summary.session.closed
        }

    let private matches (query: SessionsQuery) (row: SessionRow) =
        let snapshot = row.snapshot

        query.session_id |> Option.forall ((=) snapshot.session)
        && (query.include_ended || not row.closed)
        && (query.directory
            |> Option.forall (fun directory ->
                WorkspaceSnapshot.directory snapshot.workspace
                |> Option.exists (HostFilePath.samePath directory)))
        && (query.state |> Option.forall ((=) snapshot.state))
        && (not query.attention_only || row.priority = 0L)
        && (query.query
            |> Option.forall (fun text -> SessionDetail.matchesQuery text snapshot))

    /// A page of matching Sessions: those needing attention first, then the most recently active.
    let select (query: SessionsQuery) key matches rows =
        result {
            let pageSize = defaultArg query.page_size 30
            let culture = CultureInfo.InvariantCulture

            let parseCursor (cursor: string) =
                match cursor.Split(':', 3) with
                | [| priority; activity; session |] ->
                    match
                        Int64.TryParse(priority, NumberStyles.None, culture),
                        Int64.TryParse(activity, NumberStyles.AllowLeadingSign, culture)
                    with
                    | (true, priority), (true, activity) when
                        activity <> Int64.MinValue
                        && Result.isOk (RequestChecks.identity "Session cursor" session)
                        ->
                        Ok(priority, -activity, session)
                    | _ -> Error "Session cursor is invalid."
                | _ -> Error "Session cursor is invalid."

            let! after = traverseOption parseCursor query.cursor

            let found =
                rows
                |> List.filter (fun row -> matches row && Option.forall (fun cursor -> key row > cursor) after)
                |> List.sortBy key
                |> List.truncate (pageSize + 1)

            return List.truncate pageSize found, found.Length
        }

    let finish (rows: SessionRow list, foundCount) =
        let culture = CultureInfo.InvariantCulture

        let cursor count (last: SessionListEntry) =
            if count < foundCount then
                Some(
                    last.priority.ToString(culture)
                    + ":"
                    + last.last_activity.ToString(culture)
                    + ":"
                    + last.snapshot.session
                )
            else
                None

        let envelope cursor =
            (JsonCodec.encodeToMemory ProtocolCodecs.sessionPage (SessionPage.create [] cursor)).Length

        let emptySize = envelope None
        let buffer = ArrayBufferWriter<byte>()
        use writer = new Utf8JsonWriter(buffer, JsonCodec.compact)
        writer.WriteStartArray()
        let candidates = ResizeArray<SessionListEntry * int>()

        let rec measure rows =
            match rows with
            | [] -> ()
            | row :: rest ->
                let entry =
                    {
                        snapshot = SessionSummary.ofDetail row.snapshot
                        activity = UnicodeText.prefixUtf8Bytes (int64 SessionSummary.maxDisplayBytes) row.activity
                        priority = row.priority
                        last_activity = row.lastActivity
                    }

                JsonCodec.encode ProtocolCodecs.sessionListEntry writer entry
                writer.Flush()
                let length = buffer.WrittenCount
                candidates.Add(entry, length)

                // The empty page already includes both array brackets.
                if length - 1 <= ClientLimits.maxReplyUtf8Bytes - emptySize then
                    measure rest

        measure rows

        let rec fit count =
            let last, length = candidates[count - 1]
            let after = cursor count last
            let overhead = if after.IsSome then envelope after else emptySize

            if length - 1 <= ClientLimits.maxReplyUtf8Bytes - overhead then
                let bytes = GC.AllocateUninitializedArray<byte>(length + 1)
                buffer.WrittenSpan.Slice(0, length).CopyTo(bytes)
                bytes[length] <- byte ']'
                let entries = [ for i in 0 .. count - 1 -> fst candidates[i] ]
                SessionPage(entries, after, Some(ReadOnlyMemory bytes))
            elif count > 1 then
                // The cursor can shrink or grow independently of the prefix of entries.
                fit (count - 1)
            else
                // An abbreviated path must never become a checkout action target.
                SessionPage.create
                    [
                        { last with
                            snapshot =
                                { last.snapshot with
                                    workspace = WorkspaceSnapshot.None
                                }
                        }
                    ]
                    after

        if candidates.Count = 0 then
            SessionPage.create [] None
        else
            fit candidates.Count

    let page query rows =
        select query (fun row -> row.priority, -row.lastActivity, row.snapshot.session) (matches query) rows
        |> Result.map finish

module internal Capabilities =
    let page (tools: Map<string, ToolSpec * string>) (selected: Set<string>) (query: CapabilityQuery) =
        result {
            do!
                SettingsRequest.validate (SettingsRequest.Capabilities query)
                |> Result.map ignore

            let selected = Set.difference selected Host.AutomaticToolNames

            let matches =
                tools
                |> Map.toList
                |> List.filter (fun (name, (spec, source)) ->
                    not (Host.AutomaticToolNames.Contains name)
                    && CapabilityEntry.matches query.query name spec.description source)

            let! offset =
                match query.cursor with
                | None -> Ok 0
                | Some cursor ->
                    match Int32.TryParse cursor with
                    | true, value when value >= 0 && value <= matches.Length -> Ok value
                    | _ -> Error "Capabilities changed or cursor does not match; refresh the list."

            let entries =
                matches
                |> List.skip offset
                |> List.truncate query.page_size
                |> List.map (fun (name, (spec, source)) ->
                    let description = UnicodeText.prefixUtf8Bytes 1_024L spec.description

                    {
                        name = name
                        description = description
                        description_truncated =
                            if description.Length < spec.description.Length then
                                Some true
                            else
                                None
                        source = source
                        selected = selected.Contains name
                    })

            let page =
                {
                    session_id = query.session_id
                    entries = entries
                    cursor =
                        if offset + entries.Length < matches.Length then
                            Some(string<int>(offset + entries.Length))
                        else
                            None
                    inherited_tools = None
                }

            if
                query.session_id.IsNone
                && query.query = ""
                && query.cursor.IsNone
                && selected.Count <= ClientLimits.maxToolNames
            then
                let inherited =
                    { page with
                        inherited_tools = Some(Set.toList selected)
                    }

                if
                    Result.isOk (CapabilityPage.validate inherited)
                    && (JsonCodec.encodeToBytes ProtocolCodecs.capabilityPage inherited).Length
                       <= ClientLimits.maxReplyUtf8Bytes
                then
                    return inherited
                else
                    return page
            else
                return page
        }
