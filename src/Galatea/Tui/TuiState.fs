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

    // Reuse the committed rows across streaming frames. Only project the last revision of a burst.
    let private stream s =
        let stable, streams, pending = s.stable, s.streams, s.history.pendingApprovals

        let entries =
            lazy
                (let tail =
                    [
                        for KeyValue(_, a) in pending do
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

    let currentApproval (s: TuiState) : (string * ApprovalRequest * bool) option =
        let available id =
            not (s.deciding.Contains(s.meta.id, id))

        s.approvalOrder
        |> List.tryFind available
        |> Option.orElseWith (fun () -> List.tryHead s.approvalOrder)
        |> Option.map (fun id -> id, s.history.pendingApprovals[id], not (available id))

    let private activeStreams (children: ActiveChildSummary list) streams =
        streams
        |> Map.filter (fun agent _ ->
            agent = "root"
            || List.exists (fun (child: ActiveChildSummary) -> child.name = agent) children)

    let updateLive (live: HistorySnapshot) (s: TuiState) : TuiState =
        let streams = activeStreams live.activeChildren s.streams

        let next =
            { s with
                history =
                    { s.history with
                        latestNote = live.latestNote
                        activeChildren = live.activeChildren
                        activeProcs = live.activeProcs
                    }
                streams = streams
            }

        if streams.Count = s.streams.Count then
            next
        else
            stream next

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

        let reset history =
            { s with
                history = history
                streams = Map.empty
                tools = Map.empty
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

                let render =
                    if continuing && obj.ReferenceEquals(snapshot.entries, h.entries) then
                        stream
                    else
                        refresh

                { s with
                    history = snapshot
                    approvalOrder = List.append retained unseen
                    deciding =
                        s.deciding
                        |> Set.filter (fun (session, id) -> session <> s.meta.id || id = "" || pending.ContainsKey id)
                    streams =
                        if continuing then
                            activeStreams snapshot.activeChildren s.streams
                        else
                            Map.empty
                    tools = if continuing then s.tools else Map.empty
                }
                |> render
            | ServerEvent.EntryCommitted e when e.seq <= h.snapshotSeq -> s
            | ServerEvent.EntryCommitted e ->
                let entries, streams, tools =
                    match e.event with
                    | Event.Rewind target ->
                        List.takeWhile (fun (x: Entry) -> x.seq <= target) h.entries, Map.empty, Map.empty
                    | Event.ModelTurn _ -> List.append h.entries [ e ], s.streams.Remove "root", s.tools
                    | Event.ToolResult r -> List.append h.entries [ e ], s.streams, s.tools.Remove("root", r.callId)
                    | Event.Input _
                    | Event.Compaction _ -> List.append h.entries [ e ], s.streams, s.tools

                { s with
                    history =
                        { h with
                            entries = entries
                            snapshotSeq = e.seq
                        }
                    streams = streams
                    tools = tools
                }
                |> refresh
            | ServerEvent.Delta(agent, text) ->
                let chunks =
                    s.streams.Change(agent, fun prev -> Some(text :: Option.defaultValue [] prev))

                { s with streams = chunks } |> stream
            | ServerEvent.ToolEvent(agent, ToolEvent.Started call) ->
                { s with
                    tools = s.tools.Add((agent, call.id), call)
                    streams = s.streams.Remove agent
                }
                |> refresh
            | ServerEvent.ToolEvent(agent, ToolEvent.Finished r) ->
                let next =
                    { s with
                        tools = s.tools.Remove(agent, r.callId)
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
                    { h with
                        status = SessionStatus.Idle
                        activeChildren = []
                    }
            | ServerEvent.StatusChanged value -> status value
            | ServerEvent.BoardPosted entry -> panel TranscriptKind.Notice (Cli.boardTitle entry) entry.text s
            | ServerEvent.Error text -> info text s
            | ServerEvent.Completed outcome ->
                let doneState = reset h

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
                    IsRunningTool = not next.tools.IsEmpty
                }
        }
