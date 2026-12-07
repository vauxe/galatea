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

module internal Presentation =
    let empty: Map<SessionId, SessionDetail * SessionListEntry> = Map.empty

    /// Identifies Session events and whether their projection needs a fresh observation.
    let sessionOf =
        function
        | Event.Delta(id, _, _, _)
        | Event.Retry(id, _, _, _)
        | Event.SessionFault(id, _)
        | Event.TurnFinished(id, _) -> ValueSome(struct (id, false))
        | Event.SessionChanged id -> ValueSome(struct (id, true))
        | Event.MessageAppended stored -> ValueSome(struct (stored.message.session, true))
        | Event.TaskChanged task -> ValueSome(struct (task.session, true))
        | Event.GroupUpdated _
        | Event.GroupMessage _
        | Event.GroupDeleted _ -> ValueNone

    /// A snapshot notification when the Session changed since the last one published.
    let session
        context
        (observed: SessionObservation)
        (presentation: Map<SessionId, SessionDetail * SessionListEntry>)
        =
        let snapshot = BackendProjection.snapshot context observed
        let id = observed.summary.session.id

        let row = BackendProjection.listEntry snapshot observed.summary
        let entry = snapshot, row

        match presentation.TryFind id with
        | Some prior when prior = entry -> [], presentation
        | prior ->
            [
                if prior |> Option.forall (snd >> ((<>) row)) then
                    ServerFrame.Event(HostEvent.SummaryUpdated row)
                if prior |> Option.forall (fun (previous, _) -> previous <> snapshot) then
                    ServerFrame.Event(HostEvent.Session snapshot)
            ],
            if snapshot.state = SessionRunState.Closed then
                presentation.Remove id
            else
                presentation.Add(id, entry)

    let private snapshotOf context observed presentation =
        match observed with
        | Some observed -> session context observed presentation
        | None -> [], presentation

    let removeSessions ids presentation =
        List.fold (fun current id -> Map.remove id current) presentation ids

    /// The notifications for one core event, given the Session facts the shell observed after it.
    let event context fileLength (event: Event) observed presentation =
        match event with
        | Event.Delta(id, after, reasoning, text) ->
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

            let snapshot, presentation = snapshotOf context observed presentation
            record :: snapshot, presentation
        | Event.TaskChanged task ->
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
        | Event.SessionChanged _ -> snapshotOf context observed presentation
        | Event.GroupUpdated _
        | Event.GroupMessage _
        | Event.GroupDeleted _ -> [], presentation

/// How a selector names a root Session.
module internal Selectors =
    /// A deterministic plain file name for a root selector.
    let session (selector: string) =
        SessionId(SessionTarget.ofSelector selector)

module internal Controls =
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
    let decide context session (tasks: ActiveTaskRecord list) (question: string) (reply: string) =
        result {
            let! task =
                tasks
                |> List.tryFind (fun task ->
                    ActiveTaskState.isWaiting task.state
                    && BackendProjection.questionId task = question)
                |> ofOption "This question is no longer awaiting an answer."

            let reply = reply.Trim()

            let equals value =
                String.Equals(reply, value, StringComparison.OrdinalIgnoreCase)

            match task.state with
            | ActiveTaskState.WaitingForAnswer ->
                do! check (not (String.IsNullOrWhiteSpace reply)) "The answer must not be empty."
                return task.id, Approval.Reply reply
            | ActiveTaskState.WaitingForPermission directory when equals BackendProjection.alwaysAnswer ->
                let! rules =
                    BackendProjection.persistableRules context session task directory
                    |> ofOption "This call cannot be saved as a rule; approve it once instead."

                return task.id, Approval.Always rules
            | _ when equals BackendProjection.approveAnswer || equals "yes" -> return task.id, Approval.Once
            | _ when equals BackendProjection.denyAnswer || equals "no" -> return task.id, Approval.Deny
            | _ -> return! Error "Unrecognized permission answer."
        }

module internal Listing =
    let parseCursor (cursor: string) =
        let culture = CultureInfo.InvariantCulture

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
                Ok(priority, activity, session)
            | _ -> Error "Session cursor is invalid."
        | _ -> Error "Session cursor is invalid."


    let finish (rows: SessionListEntry list, foundCount) =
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
            | entry :: rest ->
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

module internal Capabilities =
    let page (tools: Map<string, ToolSpec * string>) (selected: Set<string>) (query: CapabilityQuery) =
        result {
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
                    match Int32.TryParse(cursor, CultureInfo.InvariantCulture) with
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

            let cursor =
                if offset + entries.Length < matches.Length then
                    Some(string<int>(offset + entries.Length))
                else
                    None

            let page =
                match query.session_id with
                | Some id -> CapabilityPage.Session(id, entries, cursor)
                | None -> CapabilityPage.Draft(entries, cursor, None)

            if
                query.session_id.IsNone
                && query.query = ""
                && query.cursor.IsNone
                && selected.Count <= ClientLimits.maxToolNames
            then
                let inherited = CapabilityPage.Draft(entries, cursor, Some(Set.toList selected))

                if
                    Result.isOk (RequestChecks.toolNames "inherited_tools" inherited.inherited_tools)
                    && (JsonCodec.encodeToBytes ProtocolCodecs.capabilityPage inherited).Length
                       <= ClientLimits.maxReplyUtf8Bytes
                then
                    return inherited
                else
                    return page
            else
                return page
        }
