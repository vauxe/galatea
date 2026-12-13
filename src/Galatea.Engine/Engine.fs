namespace Galatea.Engine

open System
open System.IO
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type SessionId = string
type ModelInfo = ModelConfig

type ApprovalDecision =
    | Approve
    | Deny of string option

type ApprovalRequest =
    {
        approvalId: string
        sessionId: SessionId
        callId: string
        agentName: string
        toolName: string
        action: string
        reason: string
    }

[<RequireQualifiedAccess>]
type SessionStatus =
    | Idle
    | Working
    | NeedsApproval

type ActiveChildSummary =
    {
        name: string
        sessionId: SessionId
        parentId: SessionId
    }

type SessionSummary =
    {
        meta: SessionMeta
        status: SessionStatus
    }

type SessionCreate =
    {
        cwd: string
        title: string
        model: string option
        autonomy: Autonomy option
        readOnly: bool
        addDirs: (string * bool) list
        env: Map<string, string>
        template: string option
        worktree: bool
    }

type HistorySnapshot =
    {
        status: SessionStatus
        pendingApprovals: Map<string, ApprovalRequest>
        activeChildren: ActiveChildSummary list
        activeProcs: ProcessSummary list
        entries: Entry list
        latestNote: string option
        snapshotSeq: int64
    }

[<RequireQualifiedAccess>]
type Setting =
    | Plan of bool
    | Model of string
    | Autonomy of Autonomy
    | AddDir of path: string * readOnly: bool

type HeadlessRequest =
    {
        sessionId: SessionId
        prompt: string
        media: MediaRef list
        jsonSchema: string option
        maxTime: TimeSpan option
        maxTokens: int64 option
        fallbackModels: string list
    }

[<RequireQualifiedAccess>]
type SessionCommand =
    | UserInput of string * MediaRef list
    | NoticeInput of text: string
    | Print of HeadlessRequest
    | Steer of string
    | BoardPost of mentions: string list * text: string
    | Approve of approvalId: string * decision: ApprovalDecision
    | Cancel
    | Compact of focus: string option
    | Rewind of toSeq: int64
    | Fork of cutSeq: int64
    | Rename of title: string
    | UpdateSettings of Setting
    | KillProc of procId: string
    | Btw of question: string

[<RequireQualifiedAccess>]
type CommandReply =
    | Accepted
    | Refused of string
    | Forked of SessionSummary
    | Answer of string
    | BoardPosted of entry: BoardEntry * notified: string list * offline: string list

type MediaUpload = { bytes: byte[] }

[<RequireQualifiedAccess>]
type ScheduleTrigger =
    | Once of DateTimeOffset
    | Cron of string

type ScheduleEntry =
    {
        id: string
        trigger: ScheduleTrigger
        session: SessionCreate
        prompt: string
        enabled: bool
    }

[<RequireQualifiedAccess>]
type ScheduleOp =
    | List
    | Add of ScheduleEntry
    | Remove of string
    | Run of string

[<RequireQualifiedAccess>]
type ScheduleReply =
    | Entries of ScheduleEntry list
    | Started of SessionId
    | Refused of string

[<RequireQualifiedAccess>]
type ServerEvent =
    | Snapshot of HistorySnapshot
    | Delta of agentName: string * text: string
    | ToolEvent of agentName: string * Galatea.Core.ToolEvent
    | EntryCommitted of Entry
    | BoardPosted of BoardEntry
    | ApprovalRequired of ApprovalRequest
    | ApprovalResolved of approvalId: string
    | StatusChanged of SessionStatus
    | Completed of Outcome
    | Error of string

[<NoEquality; NoComparison>]
type EngineClient =
    {
        listModels: CancellationToken -> Task<ModelInfo list>
        listSessions: CancellationToken -> Task<SessionSummary list>
        createSession: SessionCreate -> CancellationToken -> Task<SessionSummary>
        deleteSession: SessionId -> CancellationToken -> Task<unit>
        getBoard: SessionId -> int64 -> CancellationToken -> Task<BoardEntry list>
        getHistory: SessionId -> int64 -> CancellationToken -> Task<HistorySnapshot>
        sendCommand: SessionId -> SessionCommand -> CancellationToken -> Task<CommandReply>
        uploadMedia: SessionId -> MediaUpload -> CancellationToken -> Task<MediaRef>
        getMedia: SessionId -> string -> CancellationToken -> Task<Stream>
        subscribe: SessionId -> int64 -> CancellationToken -> IAsyncEnumerable<ServerEvent>
        manageSchedules: ScheduleOp -> CancellationToken -> Task<ScheduleReply>
    }

open System.Text
open System.Text.Json
open System.Threading.Channels
open Galatea
open Galatea.Engine.JsonPrimitives

module internal JsonSchema =
    type private Check = JsonElement -> bool

    type private Numeric =
        | Exact of decimal
        | Approximate of double

        member n.AsDouble =
            match n with
            | Exact d -> float d
            | Approximate d -> d

    let private numeric (v: JsonElement) =
        match v.TryGetDecimal() with
        | true, n -> Exact n
        | _ ->
            match v.TryGetDouble() with
            | true, d when Double.IsFinite d -> Approximate d
            | _ -> invalid "Invalid numeric bound."

    let private kind =
        function
        | "null" -> fun (v: JsonElement) -> v.ValueKind = JsonValueKind.Null
        | "boolean" -> fun v -> v.ValueKind = JsonValueKind.True || v.ValueKind = JsonValueKind.False
        | "integer" ->
            fun v ->
                v.ValueKind = JsonValueKind.Number
                && match numeric v with
                   | Exact d -> Decimal.Truncate d = d
                   | Approximate d -> Math.Truncate d = d
        | "number" -> fun v -> v.ValueKind = JsonValueKind.Number
        | "string" -> fun v -> v.ValueKind = JsonValueKind.String
        | "object" -> fun v -> v.ValueKind = JsonValueKind.Object
        | "array" -> fun v -> v.ValueKind = JsonValueKind.Array
        | name -> invalid $"Unknown type {name}."

    let rec private parse (s: JsonElement) : Check =
        let present name (x: JsonElement) = x.TryGetProperty(name: string) |> fst

        let whenKind k (test: Check) v =
            (v: JsonElement).ValueKind <> k || test v

        let obj = whenKind JsonValueKind.Object

        let alternatives decoder (v: JsonElement) =
            if v.GetArrayLength() = 0 then
                invalid "Empty alternatives."

            items decoder v

        let rule (p: JsonProperty) : Check =
            let v = p.Value

            match p.Name with
            | "title"
            | "description"
            | "$schema"
            | "default" -> fun _ -> true
            | "type" when v.ValueKind = JsonValueKind.Array ->
                let checks = alternatives (asString >> kind) v
                fun x -> List.exists (fun f -> f x) checks
            | "type" -> kind (asString v)
            | "properties" ->
                let fields = [ for field in v.EnumerateObject() -> field.Name, parse field.Value ]

                obj (fun x ->
                    fields
                    |> List.forall (fun (name, test) ->
                        match x.TryGetProperty name with
                        | true, value -> test value
                        | _ -> true))
            | "required" ->
                let names = items asString v
                obj (fun x -> List.forall (fun name -> present name x) names)
            | "additionalProperties" ->
                let allow =
                    match v.ValueKind with
                    | JsonValueKind.True -> fun _ -> true
                    | JsonValueKind.False -> fun _ -> false
                    | _ -> parse v

                let props = tryGetProperty "properties" s |> Option.map _.Clone()

                obj (fun x ->
                    x.EnumerateObject()
                    |> Seq.forall (fun field -> Option.exists (present field.Name) props || allow field.Value))
            | "items" ->
                let check = parse v
                whenKind JsonValueKind.Array (fun x -> x.EnumerateArray() |> Seq.forall check)
            | "enum" ->
                let values = alternatives _.Clone() v
                fun x -> List.exists (fun y -> JsonElement.DeepEquals(x, y)) values
            | "const" ->
                let value = v.Clone()
                fun x -> JsonElement.DeepEquals(x, value)
            | "minLength"
            | "maxLength" ->
                let bound = v.GetInt32()

                if bound < 0 then
                    invalid "Negative length bound."

                let minimum = p.Name = "minLength"

                whenKind JsonValueKind.String (fun x ->
                    let n = (asString x).EnumerateRunes() |> Seq.length
                    if minimum then n >= bound else n <= bound)
            | "minimum"
            | "maximum" ->
                let bound = numeric v
                let minimum = p.Name = "minimum"

                whenKind JsonValueKind.Number (fun x ->
                    let value = numeric x

                    let order =
                        match value, bound with
                        | Exact a, Exact b -> compare a b
                        | _ -> compare value.AsDouble bound.AsDouble

                    if minimum then order >= 0 else order <= 0)
            | "oneOf"
            | "anyOf" ->
                let checks = alternatives parse v

                if p.Name = "oneOf" then
                    fun x -> (checks |> List.sumBy (fun f -> if f x then 1 else 0)) = 1
                else
                    fun x -> checks |> List.exists (fun f -> f x)
            | name -> invalid $"Unsupported schema keyword {name}."

        let rules = [ for p in s.EnumerateObject() -> rule p ]
        fun value -> List.forall (fun f -> f value) rules

    let compile (schema: string) =
        if Encoding.UTF8.GetByteCount schema > 65536 then
            Error "Schema exceeds 64 KiB."
        else
            parseObject (ReadOnlyMemory(Encoding.UTF8.GetBytes schema)) parse
            |> Result.map (fun validate (text: string) ->
                try
                    use doc =
                        JsonDocument.Parse(text, JsonDocumentOptions(AllowDuplicateProperties = false))

                    validate doc.RootElement
                with
                | :? JsonException
                | :? InvalidOperationException -> false)

[<NoEquality; NoComparison>]
type private DeltaBuffer =
    {
        index: int64
        agent: string
        text: StringBuilder
        mutable bytes: int
    }

[<Sealed; NoEquality; NoComparison>]
type internal Subscriber(local: bool) =
    let gate = Lock()
    let events = Queue<struct (int64 * ServerEvent)>()
    let deltas = Queue<DeltaBuffer>()
    let pending = Dictionary<string, DeltaBuffer>()
    let signal = Channel.CreateBounded<unit>(1)
    let capacity = if local then 65536 else 4096
    let limit = if local then 256 * 1024 else 1024 * 1024
    let mutable buffered = 0
    let mutable index = 0L
    let mutable closed = false

    let takeDelta () =
        let chunk = deltas.Dequeue()
        buffered <- buffered - chunk.bytes

        match pending.TryGetValue chunk.agent with
        | true, current when obj.ReferenceEquals(current, chunk) -> pending.Remove chunk.agent |> ignore
        | _ -> ()

        chunk

    let append agent (text: string) =
        let bytes = Encoding.UTF8.GetByteCount text

        if bytes = 0 then
            true
        elif not local && bytes > limit - buffered then
            false
        else
            // Keep a valid suffix even if a single local chunk exceeds the whole budget.
            let text =
                if bytes <= limit then
                    text
                else
                    let start = text.Length - limit / 3
                    text.Substring(if Char.IsLowSurrogate text[start] then start + 1 else start)

            let bytes =
                if bytes <= limit then
                    bytes
                else
                    Encoding.UTF8.GetByteCount text

            let chunk =
                match pending.TryGetValue agent with
                | true, current when current.bytes + bytes <= 8192 -> current
                | _ ->
                    let chunk =
                        {
                            index = index
                            agent = agent
                            text = StringBuilder()
                            bytes = 0
                        }

                    pending[agent] <- chunk
                    deltas.Enqueue chunk
                    chunk

            chunk.text.Append text |> ignore
            chunk.bytes <- chunk.bytes + bytes
            buffered <- buffered + bytes

            while buffered > limit do
                takeDelta () |> ignore

            true

    member _.Close() =
        Sync.withLock gate (fun () ->
            closed <- true
            signal.Writer.TryComplete() |> ignore)

    member _.Publish(event: ServerEvent) =
        Sync.withLock gate (fun () ->
            let empty = events.Count = 0 && deltas.Count = 0

            let accepted =
                if closed then
                    false
                else
                    index <- index + 1L

                    match event with
                    | ServerEvent.Delta(agent, text) -> append agent text
                    | ServerEvent.Snapshot _
                    | ServerEvent.ToolEvent _
                    | ServerEvent.EntryCommitted _
                    | ServerEvent.BoardPosted _
                    | ServerEvent.ApprovalRequired _
                    | ServerEvent.ApprovalResolved _
                    | ServerEvent.StatusChanged _
                    | ServerEvent.Completed _
                    | ServerEvent.Error _ ->
                        if events.Count = capacity then
                            false
                        else
                            // Seal every agent's pending text at the event boundary.
                            pending.Clear()
                            events.Enqueue(struct (index, event))
                            true

            if empty && accepted then
                signal.Writer.TryWrite() |> ignore

            accepted)

    member _.Next(ct: CancellationToken) =
        task {
            let mutable next = None
            let mutable more = true

            while more && next.IsNone do
                next <-
                    Sync.withLock gate (fun () ->
                        let beforeDelta =
                            if events.Count = 0 then
                                false
                            else
                                let struct (i, _) = events.Peek()
                                deltas.Count = 0 || i < deltas.Peek().index

                        if beforeDelta then
                            let struct (_, event) = events.Dequeue()
                            Some event
                        elif deltas.Count > 0 then
                            let chunk = takeDelta ()
                            Some(ServerEvent.Delta(chunk.agent, chunk.text.ToString()))
                        else
                            None)

                if next.IsNone then
                    let! ready = signal.Reader.WaitToReadAsync ct
                    more <- ready
                    signal.Reader.TryRead() |> ignore

            return next
        }

module private Runtime =
    let get result =
        Result.defaultWith (IOException >> raise) result

    let dir home id =
        Path.Combine(home, "sessions", Storage.safeName id)

    let agentName (meta: SessionMeta) =
        match meta.role with
        | SessionRole.Root -> "root"
        | SessionRole.Child -> Option.get meta.childName

    let sessionStatus working pending =
        if not (Map.isEmpty pending) then
            SessionStatus.NeedsApproval
        elif working then
            SessionStatus.Working
        else
            SessionStatus.Idle

    type Input = InputSource * string * MediaRef list

    type Turn =
        | Interactive of Input
        | Headless of HeadlessRequest
        | ManualCompact of string option

    [<NoEquality; NoComparison>]
    type Run =
        {
            cts: CancellationTokenSource
            steer: Channel<Input>
            completion: TaskCompletionSource<Outcome>
            interactive: bool
            acceptsBoard: bool
        }

    let boardNotice (entry: BoardEntry) =
        $"[board #{entry.seq} from {entry.author}{BoardEntry.mentionSuffix entry}]: {entry.text}"

    let validateBoard author mentions (text: string) =
        let text = text.Trim()
        let names = List.distinct mentions

        let valid name =
            name = "root" || name = "all" || Agents.valid name

        if text = "" || text.Contains '\000' || Encoding.UTF8.GetByteCount text > 2048 then
            Error "Board text must be nonempty, NUL-free and at most 2048 UTF-8 bytes."
        elif names.Length > 8 || not (List.forall valid names) then
            Error "Mention up to 8 distinct agent names, root or all."
        elif author <> "user" && author <> "root" && List.contains "all" names then
            Error "Only root and user may mention @all."
        elif List.contains author names then
            Error "Cannot mention yourself."
        else
            Ok(names, text)

    [<Sealed; NoEquality; NoComparison>]
    type Session
        (home, config, hostEnv, writeBoard, writer: SessionWriter, initial: SessionMeta, env: Map<string, string>) =
        let gate, order = Lock(), Lock()
        let subscriptions = HashSet<Subscriber>()
        let mutable meta = initial

        let mutable seqNo = writer.LastSeq
        let mutable activeRootSeq = writer.InitialRootSeq

        let mutable pending: Map<string, ApprovalRequest * TaskCompletionSource<ApprovalDecision>> =
            Map.empty

        let mutable children: Map<string, ActiveChildSummary * (ChildCommand -> bool)> =
            Map.empty

        let broadcastsThrough = Dictionary<string, int64>()
        let mutable turnBoardStart = 0L
        let mutable current: Run option = None
        let mutable prefix: Lazy<string> option = None

        let mutable side: (CancellationTokenSource * TaskCompletionSource<unit>) option =
            None

        let processes = new ProcessTable()
        let files = Path.Combine(writer.SessionDir, "files")
        let mcp = new McpManager(config, files, home)
        let tracker = ModifiedTracker()
        let dirtyFiles = Agents.cachedGitDirtyFiles tracker hostEnv
        let mutable closing = false

        let status () =
            sessionStatus (current.IsSome || side.IsSome) pending

        let unregister (s: Subscriber) =
            Sync.withLock gate (fun () -> subscriptions.Remove s |> ignore)
            s.Close()

        // Serialize publications, including mutations that determine snapshot boundaries.
        // Subscriber queues are always written after releasing the session lock.
        let changeThen update afterPublish =
            Sync.withLock order (fun () ->
                let result, events, targets =
                    Sync.withLock gate (fun () ->
                        let before = status ()
                        let result, events = update ()
                        let after = status ()

                        let events =
                            if after = before then
                                events
                            elif after = SessionStatus.Idle then
                                // A terminal client can stop reading as soon as it sees Idle.
                                List.append events [ ServerEvent.StatusChanged after ]
                            else
                                ServerEvent.StatusChanged after :: events

                        result, events, Array.ofSeq subscriptions)

                for s in targets do
                    if not (List.forall s.Publish events) then
                        unregister s

                afterPublish result)

        let change update = changeThen update id

        // A run cannot finish its last drain between selection and delivery of a board push.
        let closeAdmission action =
            Sync.withLock order (fun () -> Sync.withLock gate action)

        let capture subscriber =
            Sync.withLock gate (fun () ->
                if closing then
                    raise (ObjectDisposedException meta.id)

                subscriber |> Option.iter (fun s -> subscriptions.Add s |> ignore)

                {
                    snapshotSeq = seqNo
                    status = status ()
                    pendingApprovals = pending |> Map.map (fun _ (req, _) -> req)
                    activeChildren = children.Values |> Seq.map fst |> List.ofSeq
                    activeProcs = processes.ListActive()
                    entries = []
                    latestNote = None
                })

        let snapshot afterSeq (live: HistorySnapshot) =
            // latestNote can predate the cursor, and a concurrent rewind can follow the watermark.
            let path =
                writer.Entries()
                |> List.takeWhile (fun e -> e.seq <= live.snapshotSeq)
                |> History.activePath

            { live with
                entries = List.skipWhile (fun e -> e.seq <= afterSeq) path
                latestNote = Journal.latestNote path
            }

        member _.Writer = writer
        member _.Meta = Sync.withLock gate (fun () -> meta)
        member _.Summary = Sync.withLock gate (fun () -> { meta = meta; status = status () })
        member _.Processes = processes
        member _.Mcp = mcp
        member _.Env = env
        member _.Tracker = tracker
        member _.DirtyFiles = dirtyFiles
        member _.Files = files

        member _.Active =
            Sync.withLock gate (fun () -> current.IsSome || side.IsSome || not (processes.ListActive().IsEmpty))

        member _.Busy = Sync.withLock gate (fun () -> current.IsSome || side.IsSome)

        // A side question can overlap inference. A rewind is admitted only while idle.
        member _.Side(ct: CancellationToken, action: CancellationToken -> Task<CommandReply>) =
            task {
                use linked = CancellationTokenSource.CreateLinkedTokenSource ct

                let joined =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let admitted =
                    change (fun () ->
                        if side.IsSome then
                            false, []
                        else
                            side <- Some(linked, joined)
                            true, [])

                if not admitted then
                    return CommandReply.Refused "SessionBusy"
                else
                    try
                        try
                            do! Task.Yield()
                            linked.Token.ThrowIfCancellationRequested()
                            return! action linked.Token
                        with :? OperationCanceledException when not ct.IsCancellationRequested ->
                            return CommandReply.Refused "Cancelled"
                    finally
                        change (fun () ->
                            side <- None
                            (), [])

                        joined.SetResult()
            }

        member _.Update value =
            writer.WriteMeta value

            Sync.withLock gate (fun () ->
                meta <- value
                prefix <- None)

        member _.Prefix make =
            let pinned =
                Sync.withLock gate (fun () ->
                    match prefix with
                    | Some value -> value
                    | None ->
                        let value = lazy (make ())
                        prefix <- Some value
                        value)

            pinned.Value

        member _.History afterSeq = capture None |> snapshot afterSeq

        member _.Subscribe(afterSeq, local, ct: CancellationToken) =
            { new IAsyncEnumerable<ServerEvent> with
                member _.GetAsyncEnumerator token =
                    let s = Subscriber local
                    let live = capture (Some s)
                    let linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token)
                    let cancel = linked.Token.Register(fun () -> unregister s)
                    let mutable first = true
                    let mutable value = ServerEvent.Snapshot live

                    { new IAsyncEnumerator<ServerEvent> with
                        member _.Current = value

                        member _.DisposeAsync() =
                            unregister s
                            cancel.Dispose()
                            linked.Dispose()
                            ValueTask()

                        member _.MoveNextAsync() =
                            ValueTask<bool>(
                                task {
                                    linked.Token.ThrowIfCancellationRequested()

                                    if first then
                                        first <- false
                                        value <- ServerEvent.Snapshot(snapshot afterSeq live)
                                        return true
                                    else
                                        let mutable reading = true
                                        let mutable ready = false

                                        while reading do
                                            let! next = s.Next linked.Token

                                            match next with
                                            | None -> reading <- false
                                            | Some(ServerEvent.EntryCommitted entry) when entry.seq <= live.snapshotSeq ->
                                                ()
                                            | Some event ->
                                                value <- event
                                                ready <- true
                                                reading <- false

                                        return ready
                                }
                            )
                    }
            }

        member _.Emit event = change (fun () -> (), [ event ])

        member _.Append event =
            task {
                let! e = writer.Append event

                let publish rootSeq (commitBoard: unit -> string option) =
                    change (fun () ->
                        seqNo <- e.seq
                        activeRootSeq <- rootSeq
                        let failure = commitBoard ()

                        (),
                        [
                            ServerEvent.EntryCommitted e
                            match failure with
                            | Some reason -> ServerEvent.Error $"History rewound. Reopen to repair the board: {reason}"
                            | None -> ()
                        ])

                match event with
                | Event.Rewind target -> do! writer.AppendBoardRewindAsync(writeBoard, target, publish target)
                | Event.Input _
                | Event.ToolResult _
                | Event.ModelTurn _
                | Event.Compaction _ -> publish e.seq (fun () -> None)

                return e
            }

        member _.ReadBoard after =
            Sync.withLock gate (fun () -> writer.ReadBoard() |> List.skipWhile (fun e -> e.seq <= after))

        member _.BoardPeers caller () =
            Sync.withLock gate (fun () ->
                [
                    if caller <> "root" && current.IsSome then
                        "root"
                    for info, _ in children.Values do
                        if info.name <> caller then
                            info.name
                ]
                |> List.distinct)

        member _.PostBoard (sender: SessionMeta option) mentions text =
            let author = sender |> Option.map agentName |> Option.defaultValue "user"

            let prepare () =
                Sync.withLock gate (fun () -> activeRootSeq)

            let commit names (apply: unit -> BoardEntry) () =
                let entry = apply ()
                let all = List.contains "all" names

                let targets =
                    [
                        match current with
                        | Some run when
                            run.acceptsBoard
                            && not run.cts.IsCancellationRequested
                            && author <> "root"
                            && (List.contains "root" names || (all && author = "user"))
                            ->
                            let source = if author = "user" then User else Notice
                            yield "root", fun message -> run.steer.Writer.TryWrite(source, message, [])
                        | Some _
                        | None -> ()

                        for info, control in children.Values do
                            if info.name <> author && (all || List.contains info.name names) then
                                if all then
                                    broadcastsThrough[info.sessionId] <- entry.seq

                                yield info.name, ChildCommand.Board >> control
                    ]

                (entry, targets), [ ServerEvent.BoardPosted entry ]

            let deliver (entry, targets) =
                let message = boardNotice entry

                let notified =
                    [
                        for name, push in targets do
                            if push message then
                                yield name
                    ]
                    |> List.distinct

                let offline =
                    entry.mentions
                    |> List.filter (fun name -> name <> "all" && name <> author && not (List.contains name notified))

                entry, notified, offline

            match validateBoard author mentions text with
            | Error reason -> Task.FromResult(Error reason)
            | Ok(names, body) ->
                writer.AppendBoardPostAsync(
                    writeBoard,
                    prepare,
                    author,
                    names,
                    body,
                    fun apply -> Ok(changeThen (commit names apply) deliver)
                )

        member _.Child (m: SessionMeta) control =
            closeAdmission (fun () ->
                let info =
                    {
                        name = agentName m
                        sessionId = m.id
                        parentId = Option.get m.parentId
                    }

                children <- children.Add(m.id, (info, control))

                // Replay only broadcasts from this turn that this child has not seen.
                let through =
                    match broadcastsThrough.TryGetValue m.id with
                    | true, seq -> seq
                    | _ -> turnBoardStart

                if writer.LastBoardSeq > through then
                    for entry in writer.ReadBoard() do
                        if entry.seq > through && List.contains "all" entry.mentions then
                            broadcastsThrough[m.id] <- entry.seq
                            control (ChildCommand.Board(boardNotice entry)) |> ignore)

        member _.RemoveChild id =
            closeAdmission (fun () -> children <- children.Remove id)

        member _.FindChild id =
            Sync.withLock gate (fun () -> children.TryFind id)

        member _.Approve(id, decision) =
            Sync.withLock gate (fun () ->
                match pending.TryFind id with
                | Some(_, tcs) when tcs.TrySetResult decision -> CommandReply.Accepted
                | _ -> CommandReply.Refused "No such pending approval.")

        member _.Ask interactive (m: SessionMeta) (call: ToolCall) reason (ct: CancellationToken) =
            task {
                let deny text = Error(Tools.error text)

                if not interactive then
                    if m.role = SessionRole.Root then
                        return Error(ToolExecution.NeedsUser reason)
                    else
                        return deny ("[Approval required] " + reason)
                else
                    let id = Guid.NewGuid().ToString "N"

                    let tcs =
                        TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let req =
                        {
                            approvalId = id
                            sessionId = m.id
                            agentName = agentName m
                            callId = call.id
                            toolName = call.name
                            action = call.args
                            reason = reason
                        }

                    change (fun () ->
                        pending <- pending.Add(id, (req, tcs))
                        (), [ ServerEvent.ApprovalRequired req ])

                    try
                        use _reg = ct.Register(fun () -> tcs.TrySetCanceled ct |> ignore)
                        let! choice = tcs.Task

                        match choice with
                        | Approve -> return Ok()
                        | Deny explanation -> return deny (defaultArg explanation "Denied by user.")
                    finally
                        change (fun () ->
                            pending <- pending.Remove id
                            (), [ ServerEvent.ApprovalResolved id ])
            }

        member _.Begin run =
            change (fun () ->
                broadcastsThrough.Clear()
                turnBoardStart <- writer.LastBoardSeq
                current <- Some run
                (), [])

        member _.TryWrite input =
            Sync.withLock gate (fun () ->
                match current with
                | Some r when r.interactive && not r.cts.IsCancellationRequested -> r.steer.Writer.TryWrite input
                | _ -> false)

        member _.Cancel() =
            Sync.withLock gate (fun () ->
                current |> Option.iter (fun run -> Sync.observeFault (run.cts.CancelAsync()))
                side |> Option.iter (fun (cts, _) -> Sync.observeFault (cts.CancelAsync())))

        member this.Finish(run: Run, outcome: Outcome) =
            task {
                // Close admission atomically with the final peek. Stay busy until queued inputs commit.
                let finish =
                    closeAdmission (fun () ->
                        if
                            outcome.IsFinished
                            && not run.cts.IsCancellationRequested
                            && (run.steer.Reader.TryPeek() |> fst)
                        then
                            false
                        else
                            run.steer.Writer.TryComplete() |> ignore
                            true)

                if finish then
                    let mutable final = outcome

                    if
                        run.interactive
                        && not outcome.IsCancelled
                        && (run.steer.Reader.TryPeek() |> fst)
                    then
                        try
                            if outcome.IsFailed then
                                for event in History.repair (writer.Entries()) do
                                    let! _ = this.Append event
                                    ()

                            let mutable input = Unchecked.defaultof<Input>

                            while run.steer.Reader.TryRead(&input) do
                                let! _ = this.Append(Event.Input input)
                                ()
                        // boundary: report journal failure and release waiters even when input persistence fails.
                        with ex ->
                            final <- Outcome.Failed ex.Message

                    change (fun () ->
                        current <- None
                        let completed = ServerEvent.Completed final

                        match final with
                        | Outcome.Failed e -> (), [ ServerEvent.Error e; completed ]
                        | Outcome.Finished _
                        | Outcome.NeedsUser _
                        | Outcome.Cancelled
                        | Outcome.Exhausted -> (), [ completed ])

                    run.completion.TrySetResult final |> ignore

                return finish
            }

        member this.Close() =
            task {
                let runs, other, subs =
                    Sync.withLock gate (fun () ->
                        closing <- true
                        current, side, Array.ofSeq subscriptions)

                this.Cancel()

                for r in Option.toList runs do
                    let! _ = r.completion.Task
                    ()

                for _, joined in Option.toList other do
                    do! joined.Task

                // Keep the writer lease through process teardown and the last
                // admitted publication. Subscribers can then drain their queues.
                try
                    use _writer = writer :> IAsyncDisposable
                    use _mcp = mcp
                    do! processes.DisposeAsync()
                finally
                    for s in subs do
                        unregister s
            }

    let systemPrefix home shared (meta: SessionMeta) catalog =
        let pinned scope =
            Memory.read home scope |> Result.map _.content |> Result.defaultValue ""

        let instructions dir =
            Workspace.readText dir "AGENTS.md" None None 32768
            |> Result.map _.text
            |> Result.defaultValue ""

        [
            $"You are Galatea, a coding agent. Workspace: {meta.cwd}. Shared directory: {shared}."
            "Use $GALATEA_SHARED for structured artifacts (contract.md, <agent>-findings.md)."
            "One writer per file. No secrets or raw logs."
            "Use board (read, post, peers) for short summaries and $GALATEA_SHARED/<file> paths. Explicit mentions send @ notifications."
            if meta.readOnly then
                "Read-only plan mode."
            for path, ro in meta.addDirs do
                $"Additional directory: {path} (read-only: {ro})"
            instructions home
            instructions meta.cwd
            Catalog.renderCatalogIndex catalog
            for t: CatalogEntry in catalog do
                if t.kind = CatalogKind.Agent && Some t.name = meta.template then
                    t.body
            pinned MemoryScope.User
            pinned (MemoryScope.Project(Memory.projectIdForWorkspace meta.cwd))
        ]
        |> String.concat "\n"

    let rec family (all: SessionMeta list) (root: SessionMeta) =
        [
            for child in all do
                if child.role = SessionRole.Child && child.parentId = Some root.id then
                    yield! family all child
            yield root
        ]

    let withMeta (s: Session) f =
        let next = f s.Meta

        s.Update
            { next with
                updatedAt = DateTimeOffset.UtcNow
            }

        CommandReply.Accepted

    let setting config (m: SessionMeta) =
        function
        | Setting.Plan enabled -> { m with readOnly = enabled }
        | Setting.Model model ->
            if not (config.models |> List.exists (fun x -> x.name = model)) then
                invalidArg "model" "Unknown model."

            { m with model = model }
        | Setting.Autonomy mode -> { m with autonomy = mode }
        | Setting.AddDir(path, ro) ->
            let path = Agents.directory m.cwd path |> get

            { m with
                addDirs = (path, ro) :: List.filter (fst >> (<>) path) m.addDirs
            }

    let mediaFile (s: Session) (id: string) =
        if not (Guid.TryParseExact(id, "N") |> fst) then
            invalidArg "fileId" "Invalid image ID."

        Storage.openRegular (Path.Combine(s.Files, Storage.safeName id)) FileAccess.Read

    let validateMedia s (media: MediaRef list) =
        for m in media do
            use file = mediaFile s m.fileId

            if
                file.Length <> m.bytes
                || not (List.contains m.mimeType [ "image/png"; "image/jpeg"; "image/gif"; "image/webp" ])
            then
                invalidArg "media" "Invalid media reference."

    let compact (loop: LoopConfig) history focus ct =
        task {
            let path = History.activePath history
            let cut = History.settledCutpoints path |> List.tryLast

            match cut with
            | None -> return Outcome.Failed "No settled turns."
            | Some n ->
                let ctx =
                    Context.project loop.systemPrefix (List.takeWhile (fun e -> e.seq <= n) path)

                if ctx.messages.IsEmpty then
                    return Outcome.Failed "No new turns."
                else
                    let ctx =
                        match focus with
                        | None -> ctx
                        | Some text ->
                            { ctx with
                                messages = ctx.messages @ [ Message.Prompt(Notice, "Summary focus: " + text, []) ]
                            }

                    let! summary = loop.ports.summarize ctx (List.map toolSpec loop.tools) ct

                    match summary with
                    | Error(InferError.ContextLimit e | InferError.Other e) -> return Outcome.Failed e
                    | Ok(text, usage) ->
                        Option.iter loop.ports.recordSpend usage
                        let! _ = loop.ports.append (Event.Compaction(n, text, usage))
                        return Outcome.Finished text
        }

    let corrected (loop: LoopConfig) history validate ct =
        task {
            let! outcome = Loop.run loop (history ()) ct

            match outcome, validate with
            | Outcome.Finished text, Some check when not (check text) ->
                let mutable correction =
                    [
                        Notice,
                        "Return only valid JSON satisfying the requested schema. Correct the preceding answer.",
                        []
                    ]

                let drain () =
                    let value = correction
                    correction <- []
                    value

                let retry =
                    { loop with
                        tools = []
                        maxSteps = 1
                        ports = { loop.ports with drainInputs = drain }
                    }

                let! final = Loop.run retry (history ()) ct

                match final with
                | Outcome.Finished answer when not (check answer) ->
                    return Outcome.Failed "JSON schema validation failed."
                | Outcome.Finished _
                | Outcome.Cancelled
                | Outcome.NeedsUser _
                | Outcome.Exhausted
                | Outcome.Failed _ -> return final
            | Outcome.Finished _, _
            | Outcome.Failed _, _
            | Outcome.Cancelled, _
            | Outcome.NeedsUser _, _
            | Outcome.Exhausted, _ -> return outcome
        }

open Runtime

[<Sealed; NoEquality; NoComparison>]
type SessionEngine internal (home: string, config: AppConfig, fetch, ?writeBoard) =
    do UnixFileStatus.raiseOpenFileLimit ()

    let writeBoard = defaultArg writeBoard Journal.writeBoard
    let home = HostPaths.resolveRealPath home |> get

    let catalogFor = Catalog.cachedLoader home

    let hostEnv =
        let env = Config.currentLaunchEnv ()
        let paths = defaultArg (Map.tryFind "PATH" env) "/usr/bin:/bin"
        env.Add("PATH", paths.Split(':') |> Array.filter Path.IsPathFullyQualified |> String.concat ":")

    let registry = Lock()
    let sessions = Dictionary<SessionId, Session>()
    let admissions = Dictionary<SessionId, Lock * int>()
    let deleting = HashSet<SessionId>()
    let mutable draining = false
    let mutable creating = 0

    let pendingChanges =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let finishChanges () =
        if draining && creating = 0 && deleting.Count = 0 && admissions.Count = 0 then
            pendingChanges.TrySetResult() |> ignore

    let mutable spent = 0L
    let gate = new SemaphoreSlim(config.maxConcurrentInfer, config.maxConcurrentInfer)
    let reviewer = new SemaphoreSlim(config.reviewConcurrency, config.reviewConcurrency)
    let dispatcher = new ProviderDispatcher(home, config, gate = gate)
    let shared id = Path.Combine(home, "shared", id)

    let ensure () =
        if draining then
            raise (InvalidOperationException "Engine is draining.")

    let count () =
        creating
        + deleting.Count
        + admissions.Count
        + (sessions
           |> Seq.filter (fun pair -> not (admissions.ContainsKey pair.Key) && pair.Value.Active)
           |> Seq.length)

    // Serialize the synchronous part of commands per ID, including first open and deletion.
    // Count waiters so shutdown cannot close a writer while an admission is in progress.
    let admit id (ct: CancellationToken) action =
        ct.ThrowIfCancellationRequested()

        let gate =
            Sync.withLock registry (fun () ->
                ensure ()

                let gate, users =
                    match admissions.TryGetValue id with
                    | true, entry -> entry
                    | _ -> Lock(), 0

                admissions[id] <- gate, users + 1
                gate)

        try
            Sync.withLock gate (fun () ->
                ct.ThrowIfCancellationRequested()
                action ())
        finally
            Sync.withLock registry (fun () ->
                let _, users = admissions[id]

                if users = 1 then
                    admissions.Remove id |> ignore
                else
                    admissions[id] <- gate, users - 1

                finishChanges ())

    let register (m: SessionMeta) env writeMeta =
        Config.ensurePrivateDir (shared m.id)
        let writer = SessionWriter.Open(home, m.id) |> get

        try
            if writeMeta then
                writer.WriteMeta m

            let session = Session(home, config, hostEnv, writeBoard, writer, m, env)
            Sync.withLock registry (fun () -> sessions.Add(m.id, session))
            session
        with _ ->
            (writer :> IDisposable).Dispose()
            reraise ()

    let withSession id ct action =
        admit id ct (fun () ->
            let existing =
                Sync.withLock registry (fun () ->
                    if deleting.Contains id then
                        raise (IOException "Session is being deleted.")

                    sessions.TryGetValue id)

            match existing with
            | true, s -> action s
            | _ ->
                let m = Journal.readMeta (dir home id) |> get

                if m.role <> SessionRole.Root || m.id <> id || m.parentId.IsSome then
                    raise (IOException "Expected a root session.")

                action (register m hostEnv false))

    let charged (usage: Usage) =
        let n = usage.input + usage.output
        Interlocked.Add(&spent, n) |> ignore
        n

    let exhausted () =
        config.budgetTokens
        |> Option.exists (fun limit -> Interlocked.Read(&spent) >= limit)

    let start (s: Session) turn (ct: CancellationToken) =
        let input, headless =
            match turn with
            | Interactive input -> Some input, None
            | Headless req -> Some(User, req.prompt, req.media), Some req
            | ManualCompact _ -> None, None

        let cts = CancellationTokenSource.CreateLinkedTokenSource ct
        headless |> Option.bind _.maxTime |> Option.iter cts.CancelAfter
        let token = cts.Token

        let run =
            {
                cts = cts
                steer = Channel.CreateUnbounded<Input>()
                completion = TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously)
                interactive = turn.IsInteractive
                acceptsBoard = input.IsSome
            }

        input |> Option.iter (fun value -> run.steer.Writer.TryWrite value |> ignore)
        let option get = Option.bind get headless
        let mutable cost = 0L

        let record u =
            Interlocked.Add(&cost, charged u) |> ignore

        let budget () =
            if
                exhausted ()
                || (option _.maxTokens |> Option.exists (fun cap -> Interlocked.Read(&cost) >= cap))
            then
                BudgetStatus.Exhausted
            else
                BudgetStatus.Ok

        let root = s.Meta
        let sharedDir = shared root.id
        let schema = option _.jsonSchema
        let validation = schema |> Option.map JsonSchema.compile

        // A struct tuple keeps the recursive callback a single argument after F# optimization.
        let rec drive
            struct (depth: int, meta: SessionMeta, writer: SessionWriter, procs: ProcessTable,
                    discovered: McpToolInfo list, drain: unit -> Input list, ct: CancellationToken)
            : Task<Outcome> =
            task {
                let files = Path.Combine(writer.SessionDir, "files")
                let name = agentName meta
                let catalog = catalogFor meta.cwd

                let prefix () =
                    systemPrefix home sharedDir meta catalog

                let prefix =
                    if depth > 0 then
                        prefix ()
                    else
                        let pinned = s.Prefix prefix

                        match schema with
                        | None -> pinned
                        | Some json -> pinned + "\nReturn a final JSON answer matching this schema: " + json

                let history = writer.Entries

                let child (m: SessionMeta) inputs childToken : Task<Outcome> =
                    task {
                        let w = SessionWriter.Open(home, m.id, keepStreamOpen = false) |> get
                        use _w = w :> IAsyncDisposable
                        let p = new ProcessTable()
                        use _p = p :> IAsyncDisposable

                        let notices () =
                            inputs () |> List.map (fun text -> Notice, text, [])

                        return! drive struct (depth + 1, m, w, p, discovered, notices, childToken)
                    }

                let agents =
                    new AgentTree(home, hostEnv, meta, depth, catalog, child, s.Child, s.RemoveChild, ct)

                use _stop =
                    { new IAsyncDisposable with
                        member _.DisposeAsync() =
                            ValueTask(agents.StopAndDisposeControlsAsync())
                    }

                let emit delta = s.Emit(ServerEvent.Delta(name, delta))

                let opts =
                    { Providers.options files with
                        model = Some meta.model
                        emitDelta = emit
                        fallbackModels = option (fun r -> Some r.fallbackModels) |> Option.defaultValue []
                        jsonSchema = if depth = 0 then schema else None
                    }

                let bindings: Tools.Bindings =
                    {
                        meta = meta
                        depth = depth
                        tracker = s.Tracker
                        dirtyFiles = s.DirtyFiles token meta.cwd
                        hostEnv = hostEnv
                        shellEnv = s.Env
                        processes = procs
                        agents = agents
                        mcp = s.Mcp
                        rootEntries = s.Writer.Entries
                        readBoard = s.ReadBoard
                        postBoard = s.PostBoard(Some meta)
                        boardPeers = s.BoardPeers name
                        approve = s.Ask run.interactive meta
                        fetch = fetch
                        spill = fun id data -> task { let! _ = writer.WriteFileAtomic id data in return id }
                        review =
                            {
                                home = home
                                workspaceRoot = meta.cwd
                                addDirs = meta.addDirs
                                sharedDir = sharedDir
                                worktreesDir = meta.worktree |> Option.map _.path |> Option.defaultValue ""
                                rootEntries = []
                                modifiedFiles = []
                                gitDirtyFiles = []
                                filesDir = files
                                config =
                                    { config with
                                        defaultModel = Some meta.model
                                    }
                                reviewSemaphore = reviewer
                                dispatcher = dispatcher
                                recordSpend = record
                            }
                    }

                let loop =
                    {
                        systemPrefix = prefix
                        compactAtTokens = config.compactAtTokens
                        allowParallelTools = true
                        maxSteps = config.maxSteps
                        tools = Tools.build bindings discovered
                        ports =
                            {
                                infer = Providers.infer dispatcher opts
                                summarize = Providers.summarize dispatcher opts
                                estimate = Providers.estimateTokens
                                append = if depth = 0 then s.Append else writer.Append
                                drainInputs = drain
                                budgetStatus = budget
                                recordSpend = record
                                emitDelta = emit
                                emitToolEvent = fun e -> s.Emit(ServerEvent.ToolEvent(name, e))
                            }
                    }

                if depth > 0 then
                    return! Loop.run loop (history ()) ct
                else
                    match turn with
                    | ManualCompact _ when budget () = BudgetStatus.Exhausted -> return Outcome.Exhausted
                    | ManualCompact hint -> return! compact loop (history ()) hint ct
                    | Interactive _
                    | Headless _ -> return! corrected loop history (validation |> Option.bind Result.toOption) ct
            }

        let drain () =
            let mutable message = Unchecked.defaultof<Input>

            [
                while run.steer.Reader.TryRead(&message) do
                    yield message
            ]

        let once () =
            task {
                try
                    match validation with
                    | Some(Error e) -> return Outcome.Failed e
                    | Some(Ok _)
                    | None ->
                        let! ready = Agents.resume home root hostEnv token

                        match ready with
                        | Error reason -> return Outcome.Failed reason
                        | Ok() ->
                            let! discovered = s.Mcp.Discover token
                            return! drive struct (0, root, s.Writer, s.Processes, get discovered, drain, token)
                with
                | :? OperationCanceledException when token.IsCancellationRequested -> return Outcome.Cancelled
                // boundary: complete the session even on a failed journal, tool or provider.
                | ex -> return Outcome.Failed ex.Message
            }

        s.Begin run

        let work =
            task {
                do! Task.Yield()
                use _owner = cts
                let mutable doneRunning = false

                while not doneRunning do
                    let! outcome = once ()
                    let! finished = s.Finish(run, outcome)
                    doneRunning <- finished
            }

        Sync.observeFault work
        run.completion.Task

    let question (s: Session) text ct =
        task {
            let m = s.Meta
            let path = s.Writer.Entries() |> History.activePath

            let path =
                if History.repair path |> List.isEmpty then
                    path
                else
                    let cut = History.settledCutpoints path |> List.tryLast |> Option.defaultValue 0L
                    List.takeWhile (fun e -> e.seq <= cut) path

            let context =
                Context.project
                    (s.Prefix(fun () -> systemPrefix home (shared m.id) m (Catalog.load home (Some m.cwd))))
                    path

            let opts =
                { Providers.options s.Files with
                    model = Some m.model
                }

            let! response =
                Providers.infer
                    dispatcher
                    opts
                    { context with
                        messages = context.messages @ [ Message.Prompt(User, text, []) ]
                    }
                    []
                    ct

            match response with
            | Error(InferError.ContextLimit e | InferError.Other e) -> return CommandReply.Refused e
            | Ok(turn, usage) ->
                usage |> Option.iter (charged >> ignore)

                match turn with
                | TurnContent.FinalText blocks ->
                    let text =
                        blocks
                        |> List.choose (function
                            | ContentBlock.Text t -> Some t
                            | ContentBlock.Opaque _ -> None)
                        |> String.concat ""

                    return CommandReply.Answer text
                | TurnContent.Refused e -> return CommandReply.Refused e
                | TurnContent.Truncated _
                | TurnContent.ToolCalls _ -> return CommandReply.Refused "Expected a complete answer."
        }

    let dispatch (s: Session) command ct =
        let accepted = Task.FromResult CommandReply.Accepted
        let refuse e = Task.FromResult(CommandReply.Refused e)
        let busy () = refuse "SessionBusy"

        let idle f = if s.Busy then busy () else f ()

        match command with
        | SessionCommand.UserInput(text, media) ->
            idle (fun () ->
                validateMedia s media
                start s (Interactive(User, text, media)) CancellationToken.None |> ignore
                accepted)
        | SessionCommand.NoticeInput text ->
            let input = Notice, text, []

            if s.TryWrite input then
                accepted
            else
                idle (fun () ->
                    start s (Interactive input) CancellationToken.None |> ignore
                    accepted)
        | SessionCommand.Print req ->
            idle (fun () ->
                validateMedia s req.media
                start s (Headless req) CancellationToken.None |> ignore
                accepted)
        | SessionCommand.BoardPost(mentions, text) ->
            task {
                match! s.PostBoard None mentions text with
                | Ok result -> return CommandReply.BoardPosted result
                | Error reason -> return CommandReply.Refused reason
            }
        | SessionCommand.Steer text ->
            if s.TryWrite(User, text, []) then
                accepted
            else
                refuse "No active turn accepting guidance."
        | SessionCommand.Approve(id, decision) -> Task.FromResult(s.Approve(id, decision))
        | SessionCommand.Cancel ->
            s.Cancel()
            accepted
        | SessionCommand.KillProc id ->
            task {
                let! result = s.Processes.Kill(id, 200)

                return
                    match result with
                    | Ok() -> CommandReply.Accepted
                    | Error e -> CommandReply.Refused e
            }
        | SessionCommand.Rename title ->
            idle (fun () -> withMeta s (fun m -> { m with title = title }) |> Task.FromResult)
        | SessionCommand.UpdateSettings change ->
            idle (fun () -> withMeta s (fun m -> setting config m change) |> Task.FromResult)
        | SessionCommand.Fork cut ->
            idle (fun () ->
                let now = DateTimeOffset.UtcNow
                let source = s.Meta

                let fork =
                    { source with
                        id = Guid.NewGuid().ToString "N"
                        cwd = source.worktree |> Option.map _.baseRepo |> Option.defaultValue source.cwd
                        worktree = None
                        createdAt = now
                        updatedAt = now
                    }

                admit fork.id ct (fun () ->
                    match Journal.forkSession home source.id cut fork with
                    | Error e -> refuse e
                    | Ok _ ->
                        let next = register fork s.Env false
                        Task.FromResult(CommandReply.Forked next.Summary)))
        | SessionCommand.Rewind target ->
            idle (fun () ->
                s.Side(
                    ct,
                    fun _ ->
                        task {
                            if not (History.isSettledCutpoint (s.Writer.Entries()) target) then
                                return CommandReply.Refused "Unsettled cutpoint."
                            else
                                let! _ = s.Append(Event.Rewind target)
                                return CommandReply.Accepted
                        }
                ))
        | SessionCommand.Compact focus ->
            idle (fun () ->
                task {
                    let! outcome = start s (ManualCompact focus) ct

                    return
                        match outcome with
                        | Outcome.Finished _ -> CommandReply.Accepted
                        | Outcome.Failed e
                        | Outcome.NeedsUser e -> CommandReply.Refused e
                        | Outcome.Exhausted -> CommandReply.Refused "Exhausted"
                        | Outcome.Cancelled -> CommandReply.Refused "Cancelled"
                })
        | SessionCommand.Btw text ->
            if exhausted () then
                refuse "Exhausted"
            else
                s.Side(ct, question s text)

    let deleteTree root =
        task {
            let all = Journal.listSessions home false |> get

            for m in family all root do
                for tree in Option.toList m.worktree do
                    let! result = Agents.cleanup home tree hostEnv true
                    get result

                Directory.Delete(dir home m.id, true)

            if Directory.Exists(shared root.id) then
                Directory.Delete(shared root.id, true)
        }

    let shutdown =
        lazy
            (task {
                Sync.withLock registry (fun () ->
                    draining <- true
                    finishChanges ())

                do! pendingChanges.Task
                let all = Sync.withLock registry (fun () -> Array.ofSeq sessions.Values)

                try
                    for s in all do
                        s.Cancel()

                    let! _ = all |> Array.map _.Close() |> Task.WhenAll
                    let metadata = Journal.listSessions home false |> get

                    for s in all do
                        for m in family metadata s.Meta do
                            for tree in Option.toList m.worktree do
                                let! _ = Agents.cleanup home tree hostEnv false
                                ()
                finally
                    (dispatcher :> IDisposable).Dispose()
                    gate.Dispose()
                    reviewer.Dispose()
            })

    new(home, config) = new SessionEngine(home, config, Web.fetch)

    member _.SpentTokens = Interlocked.Read(&spent)
    member _.ActiveSessionCount() = Sync.withLock registry count
    member _.IsDraining = Sync.withLock registry (fun () -> draining)

    member _.TryBeginIdleDrain() =
        Sync.withLock registry (fun () ->
            if count () <> 0 then
                false
            else
                draining <- true
                true)

    member _.ListModels(ct: CancellationToken) =
        ct.ThrowIfCancellationRequested()
        Task.FromResult(Providers.listConfiguredModels dispatcher)

    member _.ListSessions(ct: CancellationToken) =
        ct.ThrowIfCancellationRequested()
        let roots = Journal.listSessions home true |> get

        Sync.withLock registry (fun () ->
            [
                for m in roots do
                    if not (deleting.Contains m.id) then
                        match sessions.TryGetValue m.id with
                        | true, s -> yield s.Summary
                        | _ ->
                            yield
                                {
                                    meta = m
                                    status = SessionStatus.Idle
                                }
            ])
        |> Task.FromResult

    member _.CreateSession(request: SessionCreate, ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            Sync.withLock registry (fun () ->
                ensure ()
                creating <- creating + 1)

            try
                let cwd = Agents.directory Environment.CurrentDirectory request.cwd |> get

                let template =
                    Catalog.load home (Some cwd)
                    |> List.tryFind (fun t -> t.kind = CatalogKind.Agent && Some t.name = request.template)

                if request.template.IsSome && template.IsNone then
                    invalidArg "template" "Unknown agent template."

                let addDirs =
                    [ for path, ro in request.addDirs -> get (Agents.directory cwd path), ro ]

                let model =
                    request.model
                    |> Option.orElse (template |> Option.bind (fun t -> t.model))
                    |> Option.orElse config.defaultModel
                    |> Option.orElseWith (fun () -> config.models |> List.tryHead |> Option.map _.name)
                    |> Option.defaultValue ""

                let! worktree =
                    task {
                        if request.worktree || (template |> Option.exists (fun t -> t.worktree)) then
                            let! result = Agents.createWorktree home cwd "root" None hostEnv ct
                            return Some(get result)
                        else
                            return None
                    }

                let now = DateTimeOffset.UtcNow

                let m =
                    {
                        id = Guid.NewGuid().ToString "N"
                        title = request.title
                        role = SessionRole.Root
                        parentId = None
                        childName = None
                        template = request.template
                        cwd = worktree |> Option.map _.path |> Option.defaultValue cwd
                        worktree = worktree
                        addDirs = addDirs
                        model = model
                        autonomy = defaultArg request.autonomy config.autonomy
                        readOnly = request.readOnly || (template |> Option.exists (fun t -> t.readOnly))
                        createdAt = now
                        updatedAt = now
                    }

                let env =
                    Config.filterLaunchEnv request.env
                    |> Map.fold (fun env key value -> Map.add key value env) hostEnv

                try
                    return admit m.id ct (fun () -> (register m env true).Summary)
                with ex ->
                    for tree in Option.toList worktree do
                        let! _ = Agents.cleanup home tree hostEnv true
                        ()

                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
                    return Unchecked.defaultof<SessionSummary>
            finally
                Sync.withLock registry (fun () ->
                    creating <- creating - 1
                    finishChanges ())
        }

    member _.GetBoard(id, afterSeq, ct) =
        withSession id ct (fun s -> s.ReadBoard afterSeq) |> Task.FromResult

    member _.GetHistory(id, afterSeq, ct) =
        withSession id ct (fun s -> s.History afterSeq) |> Task.FromResult

    member _.Subscribe(id, afterSeq, ct) =
        withSession id ct (fun s -> s.Subscribe(afterSeq, false, ct))

    member internal _.LocalEvents(id, afterSeq, ct) =
        withSession id ct (fun s -> s.Subscribe(afterSeq, true, ct))

    member _.SendCommand(id, command, ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            try
                // Active children share their parent's tree. Never open a second writer or wake an idle child.
                let control guidance =
                    let child =
                        Sync.withLock registry (fun () ->
                            ensure ()

                            if sessions.ContainsKey id then
                                None
                            else
                                sessions.Values |> Seq.tryPick (fun s -> s.FindChild id))

                    child
                    |> Option.map (fun (_, push) ->
                        if push guidance then
                            CommandReply.Accepted
                        else
                            CommandReply.Refused "Child no longer available.")

                let reply =
                    match command with
                    | SessionCommand.Steer text -> control (ChildCommand.Steer text)
                    | SessionCommand.Cancel -> control ChildCommand.Cancel
                    | SessionCommand.BoardPost _
                    | SessionCommand.NoticeInput _
                    | SessionCommand.UserInput _
                    | SessionCommand.Print _
                    | SessionCommand.Approve _
                    | SessionCommand.Compact _
                    | SessionCommand.Rewind _
                    | SessionCommand.Fork _
                    | SessionCommand.Rename _
                    | SessionCommand.UpdateSettings _
                    | SessionCommand.KillProc _
                    | SessionCommand.Btw _ -> None

                match reply with
                | Some result -> return result
                | None -> return! withSession id ct (fun s -> dispatch s command ct)
            with
            | :? IOException
            | :? InvalidDataException
            | :? ArgumentException as ex -> return CommandReply.Refused ex.Message
        }

    member _.UploadMedia(id, upload: MediaUpload, ct) =
        (ct: CancellationToken).ThrowIfCancellationRequested()

        if upload.bytes.Length > 8 * 1024 * 1024 then
            invalidArg "upload" "Image too large."

        withSession id ct (fun s -> Workspace.saveImage s.Files upload.bytes)
        |> Task.FromResult

    member _.GetMedia(id, fileId, ct) =
        withSession id ct (fun s -> mediaFile s fileId :> Stream) |> Task.FromResult

    member _.TryStartHeadless(req: HeadlessRequest, ct: CancellationToken) =
        try
            withSession req.sessionId ct (fun s ->
                if s.Busy then
                    Error "SessionBusy"
                else
                    validateMedia s req.media
                    Ok(start s (Headless req) ct))
        with
        | :? IOException
        | :? InvalidDataException
        | :? ArgumentException as ex -> Error ex.Message

    member this.RunHeadless(req: HeadlessRequest, ct: CancellationToken) =
        task {
            match this.TryStartHeadless(req, ct) with
            | Ok work -> return! work
            | Error why -> return Outcome.Failed why
        }

    member _.DeleteSession(id, ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            let s =
                withSession id ct (fun s ->
                    Sync.withLock registry (fun () ->
                        deleting.Add id |> ignore
                        sessions.Remove id |> ignore)

                    s)

            try
                do! s.Close()
                do! deleteTree s.Meta
            finally
                Sync.withLock registry (fun () ->
                    deleting.Remove id |> ignore
                    finishChanges ())
        }

    member _.DisposeAsync() = ValueTask(shutdown.Value)

    interface IAsyncDisposable with
        member this.DisposeAsync() = this.DisposeAsync()

module InProcessEngineClient =
    let create (engine: SessionEngine) : EngineClient =
        {
            listModels = engine.ListModels
            listSessions = engine.ListSessions
            createSession = fun req ct -> engine.CreateSession(req, ct)
            deleteSession = fun id ct -> engine.DeleteSession(id, ct)
            getBoard = fun id after ct -> engine.GetBoard(id, after, ct)
            getHistory = fun id after ct -> engine.GetHistory(id, after, ct)
            sendCommand = fun id command ct -> engine.SendCommand(id, command, ct)
            uploadMedia = fun id req ct -> engine.UploadMedia(id, req, ct)
            getMedia = fun id file ct -> engine.GetMedia(id, file, ct)
            subscribe = fun id after ct -> engine.LocalEvents(id, after, ct)
            manageSchedules = fun _ _ -> Task.FromResult(ScheduleReply.Refused "Schedules require Galatea.Server.")
        }
