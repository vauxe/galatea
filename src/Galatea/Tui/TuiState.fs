namespace Galatea.Tui

open System
open Galatea
open Galatea.Avatar
open Galatea.Core
open Galatea.Engine
open Galatea.Terminal

type internal Completion =
    {
        start: int
        choices: string list
        index: int
    }

type internal ApprovalFrame =
    {
        sessionId: SessionId
        approvalId: string
        approveIds: string list
        denyIds: string list
    }

[<NoEquality; NoComparison>]
type internal TuiState =
    {
        history: HistorySnapshot
        prefs: TuiPreferences
        editor: TextEditor
        images: MediaRef list
        completion: Completion option
        approvalOrder: string list
        deciding: Set<SessionId * string>
        focusedAgent: SessionId option
        childStreaming: Set<SessionId>
        childTools: Set<SessionId * string>
        streams: Map<SessionId, string list>
        tools: Map<SessionId * string, ToolCall>
        notices: (int64 * TranscriptEntry) list
        revision: int64
        stable: Lazy<TranscriptEntry list>
        transcript: TranscriptState
        search: string
        matches: Set<string>
        avatar: AvatarInteraction
        director: DirectorInput
    }

    member s.meta = s.history.meta

module internal TuiState =
    let private director =
        {
            NowSeconds = 0.
            Connected = false
            HasError = false
            HasDestructiveConfirm = false
            HasQuestion = false
            HasSetupPrompt = false
            SetupCue = None
            IsThinking = false
            IsRunningTool = false
            IsExploringWebOrMcp = false
            IsStreaming = false
            StreamingChunkCount = 0
            IsTypingComposer = false
            IsBrowsingPanel = false
            ContextPressure = 0.f
            LastTurnDurationSeconds = 0.
            LastTurnToolCount = 0
            CompletedTurnRevision = 0
            CompactCompletedRevision = 0
            ClickRevision = 0
            InactivitySeconds = 0.
            CacheAgeSeconds = None
            CacheWarnSeconds = 0.
            InactivitySleepSeconds = 120.
        }

    let private item id kind title text state =
        {
            id = id
            kind = kind
            summary = TranscriptPresentation.label (Cli.display title) state
            text = Cli.display text
            state = state
            expanded = true
            complete = state <> ItemState.Streaming && state <> ItemState.Running
            readFailed = false
        }

    let private content =
        function
        | ContentBlock.Text text -> text
        | ContentBlock.Opaque _ -> ""

    let private images refs =
        refs
        |> List.map (fun (m: MediaRef) -> $"  [{m.mimeType} · {m.fileId}]")
        |> String.concat ""

    let private agentLabelOr (children: ActiveChildSummary list) id fallback =
        match children |> List.tryFind (fun child -> child.sessionId = id) with
        | None -> fallback
        | Some info ->
            if
                children
                |> List.exists (fun other -> other.name = info.name && other.sessionId <> id)
            then
                $"{info.name}·{id[..7]}"
            else
                info.name

    let agentLabel children (id: SessionId) = agentLabelOr children id id[..7]

    let approvalAgent children (a: ApprovalRequest) =
        agentLabelOr children a.sessionId a.agentName

    let private project rootId children (entries: Entry list) (tools: Map<_, ToolCall>) notices =
        let rows = ResizeArray<TranscriptEntry>()
        let calls = Collections.Generic.Dictionary<string, int * string>()
        let mutable local = List.rev notices

        let flush before =
            while not local.IsEmpty && fst local.Head < before do
                rows.Add(snd local.Head)
                local <- local.Tail

        for e in entries do
            flush e.seq
            let id = string e.seq
            let add kind title text state = rows.Add(item id kind title text state)

            match e.event with
            | Event.Input(source, text, media) ->
                let kind, label =
                    match source with
                    | InputSource.User -> UserMessage, "You"
                    | InputSource.Notice -> TranscriptKind.Notice, "Notice"

                add kind label (text + images media) ItemState.Complete
            | Event.ModelTurn(turn, _) ->
                calls.Clear()

                let answer text state =
                    add AssistantMessage "Galatea" text state

                match turn with
                | TurnContent.FinalText blocks ->
                    answer (List.map content blocks |> String.concat "") ItemState.Complete
                | TurnContent.Truncated blocks ->
                    answer (List.map content blocks |> String.concat "") ItemState.Interrupted
                | TurnContent.Refused reason -> answer reason ItemState.Refused
                | TurnContent.ToolCalls blocks ->
                    for index, block in List.indexed blocks do
                        match block with
                        | TurnBlock.Content c ->
                            let text = content c

                            if text <> "" then
                                rows.Add(item $"{id}.{index}" AssistantMessage "Galatea" text ItemState.Complete)
                        | TurnBlock.Call call ->
                            calls[call.id] <- rows.Count, call.name
                            rows.Add(item $"{id}.{index}" Tool call.name call.args ItemState.Running)
            | Event.ToolResult r ->
                let status =
                    if r.output.isError then
                        ItemState.Failed
                    else
                        ItemState.Complete

                let output = r.output.content + images r.output.images

                match calls.TryGetValue r.callId with
                | true, (i, title) ->
                    let call = rows[i]
                    rows[i] <- item call.id Tool title (call.text + "\n" + output) status
                    calls.Remove r.callId |> ignore
                | _ -> add Tool r.callId output status
            | Event.Compaction(_, text, _) -> add Compacted "Compacted" text ItemState.Complete
            | Event.Rewind _ -> ()

        flush Int64.MaxValue

        for KeyValue((agent, key), call) in tools do
            if agent <> rootId || not (calls.ContainsKey key) then
                let name = if agent = rootId then "root" else agentLabel children agent
                rows.Add(item $"tool-{agent}-{key}" Tool $"{name} · {call.name}" call.args ItemState.Running)

        List.ofSeq rows

    let private isUndecided (s: TuiState) id =
        not (s.deciding.Contains(s.meta.id, id))

    let currentApproval (s: TuiState) : (string * ApprovalRequest * bool) option =
        s.approvalOrder
        |> List.tryFind (isUndecided s)
        |> Option.orElseWith (fun () -> List.tryHead s.approvalOrder)
        |> Option.map (fun id -> id, s.history.pendingApprovals[id], not (isUndecided s id))

    let approvalFrame (s: TuiState) (request: ApprovalRequest) =
        let ids = List.filter (isUndecided s) s.approvalOrder

        {
            sessionId = s.meta.id
            approvalId = request.approvalId
            approveIds =
                ids
                |> List.filter (fun id -> s.history.pendingApprovals[id].toolName = request.toolName)
            denyIds = ids
        }

    let presentedApproval (s: TuiState) (frame: ApprovalFrame option) =
        match frame, currentApproval s with
        | Some shown, Some(id, _, false) when shown.sessionId = s.meta.id && shown.approvalId = id -> Some shown
        | _ -> None

    let actionable (s: TuiState) frame =
        if s.editor.Length = 0 then
            presentedApproval s frame
        else
            None

    let batchIds (s: TuiState) (shown: ApprovalFrame) decision =
        let ids =
            match decision with
            | Approve -> shown.approveIds
            | Deny _ -> shown.denyIds

        ids
        |> List.filter (fun id -> s.history.pendingApprovals.ContainsKey id && isUndecided s id)

    // Reuse the committed rows across streaming frames. Only project the last revision of a burst.
    let stream (s: TuiState) =
        let rootId, children = s.meta.id, s.history.activeChildren
        let questions = s.history.pendingQuestions
        let stable, streams, approval = s.stable, s.streams, currentApproval s

        let entries =
            lazy
                (let tail =
                    [
                        for KeyValue(id, q) in questions do
                            let body =
                                String.concat "\n" [ yield q.prompt; yield! q.options; yield $"/answer {id} <answer>" ]

                            yield
                                item
                                    $"question-{id}"
                                    TranscriptKind.PendingQuestion
                                    $"{q.agentName} · Question"
                                    body
                                    ItemState.Complete
                        match approval with
                        | None -> ()
                        | Some(_, a, _) ->
                            if
                                a.action.Length + a.reason.Length > 80
                                || a.action.Contains '\n'
                                || a.reason.Contains '\n'
                            then
                                yield
                                    item
                                        $"approval-{a.approvalId}"
                                        TranscriptKind.Notice
                                        $"{approvalAgent children a} · {a.toolName}"
                                        (a.action + "\n" + a.reason)
                                        ItemState.Complete
                        for KeyValue(agent, chunks) in streams do
                            let name =
                                if agent = rootId then
                                    "Galatea"
                                else
                                    agentLabel children agent

                            yield
                                item
                                    $"stream-{agent}"
                                    AssistantMessage
                                    name
                                    (List.rev chunks |> String.concat "")
                                    ItemState.Streaming
                    ]

                 if tail.IsEmpty then
                     stable.Value
                 else
                     List.append stable.Value tail)

        { s with
            transcript = s.transcript.SetEntriesDeferred entries
        }

    let private refresh (s: TuiState) =
        let rootId, children = s.meta.id, s.history.activeChildren
        let entries, tools, notices = s.history.entries, s.tools, s.notices

        stream
            { s with
                stable = lazy (project rootId children entries tools notices)
            }

    let create history prefs : TuiState =
        {
            history = history
            prefs = prefs
            editor = TextEditor()
            images = []
            completion = None
            approvalOrder = Map.keys history.pendingApprovals |> List.ofSeq
            deciding = Set.empty
            focusedAgent = None
            childStreaming = Set.empty
            childTools = Set.empty
            streams = Map.empty
            tools = Map.empty
            notices = []
            revision = 0L
            stable = lazy []
            transcript = TranscriptState()
            search = ""
            matches = Set.empty
            avatar = AvatarInteraction.initial
            director = AvatarDirectorBridge.advance director (ServerEvent.Snapshot history)
        }
        |> refresh

    let private visible rootId focus agent =
        agent = rootId || Option.contains agent focus

    let focusAgent (target: SessionId option) (s: TuiState) : TuiState =
        let show = visible s.meta.id target
        let streams, hiddenStreams = Map.partition (fun agent _ -> show agent) s.streams
        let tools, hiddenTools = Map.partition (fun (agent, _) _ -> show agent) s.tools

        // Keep only activity markers when leaving focus. Calls begun off-screen stay
        // collapsed until Finished because their arguments were never retained.
        let streaming =
            match target with
            | Some agent -> s.childStreaming.Remove agent
            | None -> s.childStreaming

        { s with
            focusedAgent = target
            streams = streams
            tools = tools
            childStreaming = Map.fold (fun acc agent _ -> Set.add agent acc) streaming hiddenStreams
            childTools = Map.fold (fun acc key _ -> Set.add key acc) s.childTools hiddenTools
            notices =
                if target = s.focusedAgent then
                    s.notices
                else
                    s.notices |> List.filter (fun (_, row) -> row.kind <> Tool)
        }
        |> refresh

    let private activeStreams (children: ActiveChildSummary list) (s: TuiState) =
        let ids = Collections.Generic.HashSet<SessionId>(StringComparer.Ordinal)

        for child in children do
            ids.Add child.sessionId |> ignore

        let active agent = agent = s.meta.id || ids.Contains agent

        let retain keep items =
            if Set.forall keep items then
                items
            else
                Set.filter keep items

        { s with
            streams = s.streams |> Map.filter (fun agent _ -> active agent)
            tools = s.tools |> Map.filter (fun (agent, _) _ -> active agent)
            childStreaming = s.childStreaming |> retain ids.Contains
            childTools = s.childTools |> retain (fun (agent, _) -> ids.Contains agent)
        }

    let private refreshLive (s: TuiState) (next: TuiState) =
        let before, after = s.history.activeChildren, next.history.activeChildren

        let relabel =
            s.focusedAgent
            |> Option.exists (fun id -> agentLabel before id <> agentLabel after id)

        if
            next.tools.Count <> s.tools.Count
            || not (obj.ReferenceEquals(s.history.entries, next.history.entries))
            || (relabel && Map.exists (fun (id, _) _ -> id <> s.meta.id) next.tools)
        then
            refresh next
        elif
            next.streams.Count <> s.streams.Count
            || (relabel && Map.exists (fun id _ -> id <> s.meta.id) next.streams)
            || not (obj.ReferenceEquals(s.history.pendingQuestions, next.history.pendingQuestions))
            || not (obj.ReferenceEquals(s.history.pendingApprovals, next.history.pendingApprovals))
            || (currentApproval next
                |> Option.exists (fun (_, a, _) -> approvalAgent before a <> approvalAgent after a))
        then
            stream next
        else
            next

    let panel kind title text s =
        let n = s.revision + 1L
        let row = item $"local-{n}" kind title text ItemState.Complete

        { s with
            revision = n
            notices = (s.history.snapshotSeq, row) :: List.truncate 63 s.notices
        }
        |> refresh

    let info text s =
        panel TranscriptKind.Notice "Info" text s

    let edit (editor: TextEditor) (s: TuiState) : TuiState =
        if editor.Length > 1048576 then
            info "Draft exceeds 1 MiB." s
        else
            { s with
                editor = editor
                completion = None
                director.IsTypingComposer = editor.Length > 0
            }

    let complete popup s =
        let choice = popup.choices[popup.index]
        let editor = s.editor.SetCursor(popup.start, true).Insert choice
        edit editor s

    let search (query: string) (s: TuiState) =
        let matches =
            project s.meta.id s.history.activeChildren s.history.entries Map.empty []
            |> List.filter (fun row -> query <> "" && row.text.Contains(query, StringComparison.OrdinalIgnoreCase))

        let lines =
            matches
            |> List.truncate 50
            |> List.map (fun row -> $"#{row.id}  {TranscriptPresentation.excerpt 100 row.text}")

        let next =
            { s with
                search = query
                matches = matches |> List.map _.id |> Set.ofList
            }

        panel TranscriptKind.Notice $"Search · {matches.Length} matches" (String.concat "\n" lines) next

    let advance (event: ServerEvent) s : TuiState =
        let h = s.history

        let track runId =
            if h.activeRunId.IsSome then
                s
            else
                { s with
                    history.activeRunId = Some runId
                }

        let reset state =
            { state with
                focusedAgent = None
                streams = Map.empty
                tools = Map.empty
                childStreaming = Set.empty
                childTools = Set.empty
            }
            |> refresh

        let next =
            match event with
            | ServerEvent.Snapshot snapshot ->
                let pending = snapshot.pendingApprovals
                let retained = s.approvalOrder |> List.filter pending.ContainsKey

                let unseen =
                    [
                        for KeyValue(id, _) in pending do
                            if not (h.pendingApprovals.ContainsKey id) then
                                yield id
                    ]

                let continuing =
                    snapshot.status <> SessionStatus.Idle
                    && snapshot.snapshotSeq = h.snapshotSeq
                    && snapshot.activeRunId = h.activeRunId

                let restored =
                    { s with
                        history = snapshot
                        approvalOrder = List.append retained unseen
                        deciding =
                            s.deciding
                            |> Set.filter (fun (session, id) ->
                                session <> s.meta.id || id = "" || pending.ContainsKey id)
                    }

                if continuing then
                    activeStreams snapshot.activeChildren restored |> refreshLive s
                else
                    reset restored
            | ServerEvent.MetadataChanged meta -> { s with history.meta = meta }
            | ServerEvent.ProcStarted p ->
                { s with
                    history.activeProcs = p :: h.activeProcs
                }
            | ServerEvent.ProcStopped id ->
                { s with
                    history.activeProcs = h.activeProcs |> List.filter (fun p -> p.procId <> id)
                }
            | ServerEvent.ChildStarted child ->
                { s with
                    history.activeChildren = child :: h.activeChildren
                }
                |> refreshLive s
            | ServerEvent.ChildStopped id ->
                { s with
                    history.activeChildren = h.activeChildren |> List.filter (fun child -> child.sessionId <> id)
                    streams = s.streams.Remove id
                    childStreaming = s.childStreaming.Remove id
                    tools = s.tools |> Map.filter (fun (agent, _) _ -> agent <> id)
                    childTools = s.childTools |> Set.filter (fun (agent, _) -> agent <> id)
                }
                |> refreshLive s
            | ServerEvent.QuestionRequired q ->
                { s with
                    history.pendingQuestions = h.pendingQuestions.Add(q.questionId, q)
                }
                |> stream
            | ServerEvent.QuestionResolved id ->
                { s with
                    history.pendingQuestions = h.pendingQuestions.Remove id
                }
                |> stream
            | ServerEvent.EntryCommitted e when e.seq <= h.snapshotSeq -> s
            | ServerEvent.EntryCommitted e ->
                let history entries =
                    { h with
                        entries = entries
                        snapshotSeq = e.seq
                        latestNote =
                            match e.event with
                            | Event.Rewind _
                            | Event.Compaction _
                            | Event.ToolResult { output = { isError = false } } -> Journal.latestNote entries
                            | Event.ToolResult _
                            | Event.Input _
                            | Event.ModelTurn _ -> h.latestNote
                    }

                let append streams tools =
                    { s with
                        history = history (List.append h.entries [ e ])
                        streams = streams
                        tools = tools
                    }
                    |> refresh

                match e.event with
                | Event.Rewind target ->
                    let kept = h.entries |> List.takeWhile (fun x -> x.seq <= target)
                    reset { s with history = history kept }
                | Event.ModelTurn _ -> append (s.streams.Remove s.meta.id) s.tools
                | Event.ToolResult r -> append s.streams (s.tools.Remove(s.meta.id, r.callId))
                | Event.Input _
                | Event.Compaction _ -> append s.streams s.tools
            | ServerEvent.Delta(runId, agent, _, _) when not (visible s.meta.id s.focusedAgent agent) ->
                { track runId with
                    childStreaming = s.childStreaming.Add agent
                }
            | ServerEvent.Delta(runId, agent, _, text) ->
                let chunks =
                    s.streams.Change(agent, fun prev -> Some(text :: Option.defaultValue [] prev))

                { track runId with streams = chunks } |> stream
            | ServerEvent.ToolEvent(runId, agent, _, ToolEvent.Started call) when
                not (visible s.meta.id s.focusedAgent agent)
                ->
                { track runId with
                    childStreaming = s.childStreaming.Remove agent
                    childTools = s.childTools.Add(agent, call.id)
                }
            | ServerEvent.ToolEvent(runId, agent, _, ToolEvent.Started call) ->
                { track runId with
                    tools = s.tools.Add((agent, call.id), call)
                    streams = s.streams.Remove agent
                }
                |> refresh
            | ServerEvent.ToolEvent(runId, agent, _, ToolEvent.Finished r) when
                not (visible s.meta.id s.focusedAgent agent)
                ->
                { track runId with
                    childTools = s.childTools.Remove(agent, r.callId)
                }
            | ServerEvent.ToolEvent(runId, agent, agentName, ToolEvent.Finished r) ->
                let next =
                    { track runId with
                        tools = s.tools.Remove(agent, r.callId)
                        childTools = s.childTools.Remove(agent, r.callId)
                    }

                if agent = s.meta.id then
                    refresh next
                else
                    let name = agentLabelOr h.activeChildren agent agentName
                    panel Tool $"{name} · {r.callId}" r.output.content next
            | ServerEvent.ApprovalRequired req ->
                { track req.runId with
                    approvalOrder =
                        if h.pendingApprovals.ContainsKey req.approvalId then
                            s.approvalOrder
                        else
                            List.append s.approvalOrder [ req.approvalId ]
                    history.pendingApprovals = h.pendingApprovals.Add(req.approvalId, req)
                }
                |> stream
            | ServerEvent.ApprovalResolved id ->
                { s with
                    approvalOrder = List.filter ((<>) id) s.approvalOrder
                    deciding = s.deciding.Remove(s.meta.id, id)
                    history.pendingApprovals = h.pendingApprovals.Remove id
                }
                |> stream
            | ServerEvent.StatusChanged SessionStatus.Idle ->
                reset
                    { s with
                        history.status = SessionStatus.Idle
                        history.activeRunId = None
                        history.activeChildren = []
                    }
            | ServerEvent.StatusChanged value -> { s with history.status = value }
            | ServerEvent.Error text -> info text s
            | ServerEvent.Completed { outcome = outcome } ->
                let doneState = reset { s with history.activeRunId = None }

                match outcome with
                | Outcome.Finished _ -> doneState
                | Outcome.Failed text when s.notices |> List.tryHead |> Option.exists (fun (_, row) -> row.text = text) ->
                    doneState
                | Outcome.Failed text
                | Outcome.NeedsUser text -> info text doneState
                | Outcome.Cancelled -> info "Cancelled" doneState
                | Outcome.Exhausted -> info "Budget exhausted" doneState

        let input = AvatarDirectorBridge.advance s.director event

        { next with
            director =
                { input with
                    HasQuestion =
                        input.HasQuestion
                        || not next.history.pendingApprovals.IsEmpty
                        || not next.history.pendingQuestions.IsEmpty
                    IsRunningTool = not next.tools.IsEmpty || not next.childTools.IsEmpty
                }
        }
