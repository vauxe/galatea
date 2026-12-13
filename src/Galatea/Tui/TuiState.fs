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

[<NoEquality; NoComparison>]
type internal TuiState =
    {
        meta: SessionMeta
        history: HistorySnapshot
        prefs: TuiPreferences
        editor: TextEditor
        images: MediaRef list
        completion: Completion option
        approvalOrder: string list
        deciding: Set<SessionId * string>
        focusedAgent: string option
        childStreaming: Set<string>
        childTools: Set<string * string>
        streams: Map<string, string list>
        tools: Map<string * string, ToolCall>
        notices: (int64 * TranscriptEntry) list
        revision: int64
        stable: Lazy<TranscriptEntry list>
        transcript: TranscriptState
        search: string
        matches: Set<string>
        avatar: AvatarInteraction
        director: DirectorInput
    }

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

    let private project (entries: Entry list) (tools: Map<_, ToolCall>) notices =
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
            if agent <> "root" || not (calls.ContainsKey key) then
                rows.Add(item $"tool-{agent}-{key}" Tool $"{agent} · {call.name}" call.args ItemState.Running)

        List.ofSeq rows

    let isUndecided (s: TuiState) id =
        not (s.deciding.Contains(s.meta.id, id))

    let undecidedApprovalCount (s: TuiState) : int =
        s.approvalOrder |> List.sumBy (fun id -> if isUndecided s id then 1 else 0)

    let currentApproval (s: TuiState) : (string * ApprovalRequest * bool) option =
        s.approvalOrder
        |> List.tryFind (isUndecided s)
        |> Option.orElseWith (fun () -> List.tryHead s.approvalOrder)
        |> Option.map (fun id -> id, s.history.pendingApprovals[id], not (isUndecided s id))

    // Reuse the committed rows across streaming frames. Only project the last revision of a burst.
    let stream s =
        let stable, streams, approval = s.stable, s.streams, currentApproval s

        let entries =
            lazy
                (let tail =
                    [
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
                                        $"{a.agentName} · {a.toolName}"
                                        (a.action + "\n" + a.reason)
                                        ItemState.Complete
                        for KeyValue(agent, chunks) in streams do
                            let name = if agent = "root" then "Galatea" else agent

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

    let private refresh s =
        let entries, tools, notices = s.history.entries, s.tools, s.notices

        stream
            { s with
                stable = lazy (project entries tools notices)
            }

    let create meta history prefs : TuiState =
        {
            meta = meta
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

    let private visible focus agent =
        agent = "root" || Option.contains agent focus

    let focusAgent (target: string option) (s: TuiState) : TuiState =
        let show = visible target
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
        let names = Collections.Generic.HashSet<string>(StringComparer.Ordinal)

        for child in children do
            names.Add child.name |> ignore

        let active agent = agent = "root" || names.Contains agent

        // Most polls keep every live marker. Reuse the sets in that case.
        let retain keep items =
            if Set.forall keep items then
                items
            else
                Set.filter keep items

        { s with
            streams = s.streams |> Map.filter (fun agent _ -> active agent)
            tools = s.tools |> Map.filter (fun (agent, _) _ -> active agent)
            childStreaming = s.childStreaming |> retain names.Contains
            childTools = s.childTools |> retain (fun (agent, _) -> names.Contains agent)
        }

    let updateLive (live: HistorySnapshot) (s: TuiState) : TuiState =
        let active = activeStreams live.activeChildren s

        let next =
            { active with
                history =
                    { s.history with
                        latestNote = live.latestNote
                        activeChildren = live.activeChildren
                        activeProcs = live.activeProcs
                    }
                director =
                    { s.director with
                        IsRunningTool = not active.tools.IsEmpty || not active.childTools.IsEmpty
                    }
            }

        if next.tools.Count <> s.tools.Count then refresh next
        elif next.streams.Count <> s.streams.Count then stream next
        else next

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
                director =
                    { s.director with
                        IsTypingComposer = editor.Length > 0
                    }
            }

    let complete popup s =
        let choice = popup.choices[popup.index]
        let editor = s.editor.SetCursor(popup.start, true).Insert choice
        edit editor s

    let search (query: string) s =
        let matches =
            project s.history.entries Map.empty []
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

        let reset state =
            { state with
                focusedAgent = None
                streams = Map.empty
                tools = Map.empty
                childStreaming = Set.empty
                childTools = Set.empty
            }
            |> refresh

        let status status =
            { s with
                history = { h with status = status }
            }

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
                    snapshot.status <> SessionStatus.Idle && snapshot.snapshotSeq = h.snapshotSeq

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
                    let active = activeStreams snapshot.activeChildren restored

                    if
                        active.tools.Count = s.tools.Count
                        && obj.ReferenceEquals(snapshot.entries, h.entries)
                    then
                        stream active
                    else
                        refresh active
                else
                    reset restored
            | ServerEvent.EntryCommitted e when e.seq <= h.snapshotSeq -> s
            | ServerEvent.EntryCommitted e ->
                let history entries =
                    { h with
                        entries = entries
                        snapshotSeq = e.seq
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
                | Event.ModelTurn _ -> append (s.streams.Remove "root") s.tools
                | Event.ToolResult r -> append s.streams (s.tools.Remove("root", r.callId))
                | Event.Input _
                | Event.Compaction _ -> append s.streams s.tools
            | ServerEvent.Delta(agent, _) when not (visible s.focusedAgent agent) ->
                { s with
                    childStreaming = s.childStreaming.Add agent
                }
            | ServerEvent.Delta(agent, text) ->
                let chunks =
                    s.streams.Change(agent, fun prev -> Some(text :: Option.defaultValue [] prev))

                { s with streams = chunks } |> stream
            | ServerEvent.ToolEvent(agent, ToolEvent.Started call) when not (visible s.focusedAgent agent) ->
                { s with
                    childStreaming = s.childStreaming.Remove agent
                    childTools = s.childTools.Add(agent, call.id)
                }
            | ServerEvent.ToolEvent(agent, ToolEvent.Started call) ->
                { s with
                    tools = s.tools.Add((agent, call.id), call)
                    streams = s.streams.Remove agent
                }
                |> refresh
            | ServerEvent.ToolEvent(agent, ToolEvent.Finished r) when not (visible s.focusedAgent agent) ->
                { s with
                    childTools = s.childTools.Remove(agent, r.callId)
                }
            | ServerEvent.ToolEvent(agent, ToolEvent.Finished r) ->
                let next =
                    { s with
                        tools = s.tools.Remove(agent, r.callId)
                        childTools = s.childTools.Remove(agent, r.callId)
                    }

                if agent = "root" then
                    refresh next
                else
                    panel Tool $"{agent} · {r.callId}" r.output.content next
            | ServerEvent.ApprovalRequired req ->
                { s with
                    approvalOrder =
                        if h.pendingApprovals.ContainsKey req.approvalId then
                            s.approvalOrder
                        else
                            List.append s.approvalOrder [ req.approvalId ]
                    history =
                        { h with
                            pendingApprovals = h.pendingApprovals.Add(req.approvalId, req)
                        }
                }
                |> stream
            | ServerEvent.ApprovalResolved id ->
                { s with
                    approvalOrder = List.filter ((<>) id) s.approvalOrder
                    deciding = s.deciding.Remove(s.meta.id, id)
                    history =
                        { h with
                            pendingApprovals = h.pendingApprovals.Remove id
                        }
                }
                |> stream
            | ServerEvent.StatusChanged SessionStatus.Idle ->
                reset
                    { s with
                        history =
                            { h with
                                status = SessionStatus.Idle
                                activeChildren = []
                            }
                    }
            | ServerEvent.StatusChanged value -> status value
            | ServerEvent.BoardPosted entry -> panel TranscriptKind.Notice (Cli.boardTitle entry) entry.text s
            | ServerEvent.Error text -> info text s
            | ServerEvent.Completed outcome ->
                let doneState = reset s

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
                    HasQuestion = input.HasQuestion || not next.history.pendingApprovals.IsEmpty
                    IsRunningTool = not next.tools.IsEmpty || not next.childTools.IsEmpty
                }
        }
