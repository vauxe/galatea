namespace Galatea.Engine

open System
open System.IO
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type ModelInfo = ModelConfig
type RunId = string

module RunId =
    let isValid (id: RunId) =
        id.Length = 32 && (Guid.TryParseExact(id, "N") |> fst)

type RunResult =
    {
        runId: RunId
        outcome: Outcome
        spentTokens: int64
    }

[<RequireQualifiedAccess>]
type RunState =
    | Running
    | Completed of RunResult
    | Unknown

type ApprovalDecision =
    | Approve
    | Deny of string option

type QuestionRequest =
    {
        questionId: string
        sessionId: SessionId
        agentName: string
        prompt: string
        options: string list
    }

type ApprovalRequest =
    {
        approvalId: string
        runId: RunId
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

module SessionCreate =
    open Galatea.Engine.JsonPrimitives

    let write w (s: SessionCreate) =
        str w "cwd" s.cwd
        str w "title" s.title
        optStr w "template" s.template
        optStr w "model" s.model
        optStr w "autonomy" (Option.map Config.autonomyName s.autonomy)
        flag w "worktree" s.worktree
        flag w "readOnly" s.readOnly
        SessionMeta.writeDirs w s.addDirs

        if not s.env.IsEmpty then
            fields w "env" (fun w -> Config.filterLaunchEnv s.env |> Map.iter (str w))

    let read e : SessionCreate =
        {
            cwd = getString "cwd" e
            title = getString "title" e
            template = tryGetString "template" e
            model = tryGetString "model" e
            autonomy = Option.map Config.parseAutonomy (tryGetString "autonomy" e)
            addDirs = SessionMeta.readDirs e
            readOnly = getBool "readOnly" e
            worktree = getBool "worktree" e
            env =
                match tryGetProperty "env" e with
                | None -> Map.empty
                | Some o ->
                    [ for p in o.EnumerateObject() -> p.Name, asString p.Value ]
                    |> Map.ofList
                    |> Config.filterLaunchEnv
        }

type HistorySnapshot =
    {
        meta: SessionMeta
        status: SessionStatus
        activeRunId: RunId option
        pendingApprovals: Map<string, ApprovalRequest>
        pendingQuestions: Map<string, QuestionRequest>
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
    | AnswerQuestion of questionId: string * answer: string
    | Approve of approvalId: string * decision: ApprovalDecision
    | Cancel
    | CancelRun of runId: RunId
    | Compact of focus: string option
    | Rewind of toSeq: int64
    | Fork of cutSeq: int64
    | Rename of title: string
    | UpdateSettings of Setting list
    | KillProc of procId: string
    | Btw of question: string

[<RequireQualifiedAccess>]
type CommandReply =
    | Accepted
    | Started of runId: RunId
    | Refused of string
    | Forked of SessionSummary
    | Answer of string

type MediaUpload = { bytes: byte[] }

[<RequireQualifiedAccess>]
type ServerEvent =
    | Snapshot of HistorySnapshot
    | MetadataChanged of SessionMeta
    | ChildStarted of ActiveChildSummary
    | ChildStopped of sessionId: SessionId
    | ProcStarted of ProcessSummary
    | ProcStopped of procId: string
    | QuestionRequired of QuestionRequest
    | QuestionResolved of questionId: string
    | Delta of runId: RunId * agentId: SessionId * agentName: string * text: string
    | ToolEvent of runId: RunId * agentId: SessionId * agentName: string * Galatea.Core.ToolEvent
    | EntryCommitted of Entry
    | ApprovalRequired of ApprovalRequest
    | ApprovalResolved of approvalId: string
    | StatusChanged of SessionStatus
    | Completed of RunResult
    | Error of string

[<NoEquality; NoComparison>]
type EngineClient =
    {
        listModels: CancellationToken -> Task<ModelInfo list>
        listSessions: CancellationToken -> Task<SessionSummary list>
        createSession: SessionCreate -> CancellationToken -> Task<SessionSummary>
        deleteSession: SessionId -> CancellationToken -> Task<unit>
        getHistory: SessionId -> int64 -> CancellationToken -> Task<HistorySnapshot>
        getRun: SessionId -> RunId -> CancellationToken -> Task<RunState>
        sendCommand: SessionId -> SessionCommand -> CancellationToken -> Task<CommandReply>
        uploadMedia: SessionId -> MediaUpload -> CancellationToken -> Task<MediaRef>
        getMedia: SessionId -> string -> CancellationToken -> Task<Stream>
        subscribe: SessionId -> int64 -> CancellationToken -> IAsyncEnumerable<ServerEvent>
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
        runId: RunId
        agentId: SessionId
        agentName: string
        text: StringBuilder
        mutable bytes: int
    }

[<Sealed; NoEquality; NoComparison>]
type internal Subscriber(local: bool) =
    let gate = Lock()
    let events = Queue<struct (int64 * ServerEvent)>()
    let deltas = Queue<DeltaBuffer>()
    let pending = Dictionary<struct (RunId * SessionId), DeltaBuffer>()
    let signal = Channel.CreateBounded<unit>(1)
    let capacity = if local then 65536 else 4096
    let limit = if local then 256 * 1024 else 1024 * 1024
    let mutable buffered = 0
    let mutable index = 0L
    let mutable closed = false

    let takeDelta () =
        let chunk = deltas.Dequeue()
        buffered <- buffered - chunk.bytes

        let key = struct (chunk.runId, chunk.agentId)

        match pending.TryGetValue key with
        | true, current when obj.ReferenceEquals(current, chunk) -> pending.Remove key |> ignore
        | _ -> ()

        chunk

    let append runId agentId agentName (text: string) =
        let key = struct (runId, agentId)
        let bytes = Encoding.UTF8.GetByteCount text

        if bytes = 0 then
            true
        elif not local && bytes > limit - buffered then
            false
        else
            // Keep a valid suffix even if a single local chunk exceeds the whole budget.
            let struct (text, bytes) =
                if bytes <= limit then
                    struct (text, bytes)
                else
                    let start = text.Length - limit / 3

                    let suffix =
                        text.Substring(if Char.IsLowSurrogate text[start] then start + 1 else start)

                    struct (suffix, Encoding.UTF8.GetByteCount suffix)

            let chunk =
                match pending.TryGetValue key with
                | true, current when current.bytes + bytes <= 8192 -> current
                | _ ->
                    let chunk =
                        {
                            index = index
                            runId = runId
                            agentId = agentId
                            agentName = agentName
                            text = StringBuilder()
                            bytes = 0
                        }

                    pending[key] <- chunk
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
                    | ServerEvent.Delta(runId, agentId, name, text) -> append runId agentId name text
                    | ServerEvent.Snapshot _
                    | ServerEvent.MetadataChanged _
                    | ServerEvent.ChildStarted _
                    | ServerEvent.ChildStopped _
                    | ServerEvent.ProcStarted _
                    | ServerEvent.ProcStopped _
                    | ServerEvent.QuestionRequired _
                    | ServerEvent.QuestionResolved _
                    | ServerEvent.ToolEvent _
                    | ServerEvent.EntryCommitted _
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
                            Some(ServerEvent.Delta(chunk.runId, chunk.agentId, chunk.agentName, chunk.text.ToString()))
                        else
                            None)

                if next.IsNone then
                    let! ready = signal.Reader.WaitToReadAsync ct
                    more <- ready
                    signal.Reader.TryRead() |> ignore

            return next
        }

type internal UsageAnchor =
    {
        turnSeq: int64
        servedScope: ReplayScope
        summary: string option
        totalTokens: int64
    }

module internal UsageAnchor =
    let estimate anchor scope prefix useAnchor summary (window: Entry list) tools =
        let replay () =
            Providers.estimateTokens scope (Context.render prefix summary window) tools

        match anchor with
        | Some a when useAnchor && Some a.servedScope = scope && a.summary = summary ->
            match List.skipWhile (fun e -> e.seq > a.turnSeq) window with
            | entry :: _ when entry.seq = a.turnSeq ->
                let delta = List.takeWhile (fun e -> e.seq > a.turnSeq) window
                a.totalTokens + Providers.estimateTokens scope (Context.render "" None delta) []
            | _ -> replay ()
        | Some _
        | None -> replay ()

module private Runtime =
    let get result =
        Result.defaultWith (IOException >> raise) result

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
            runId: RunId
            cts: CancellationTokenSource
            steer: Channel<Input>
            completion: TaskCompletionSource<RunResult>
            approvalTtl: TimeSpan option
            scopedProcesses: ProcessTable option
            interactive: bool
        }

    // Admission is already closed. Settle outstanding tool calls before appending accepted input.
    let settleInputs (writer: SessionWriter) append toInput queued =
        task {
            for event in History.repair (writer.Entries()) do
                let! _ = append event
                ()

            for value in queued do
                let! _ = append (Event.Input(toInput value))
                ()
        }

    let projectHistory afterSeq (live: HistorySnapshot) entries =
        let path = History.activePath entries

        { live with
            entries = List.skipWhile (fun e -> e.seq <= afterSeq) path
            latestNote = Journal.latestNoteOnPath path
        }

    [<Sealed; NoEquality; NoComparison>]
    type Session
        (
            home,
            config,
            hostEnv,
            writer: SessionWriter,
            initial: SessionMeta,
            childIndex: ChildIndexCache,
            env: Map<string, string>,
            createProcesses: (ProcessChange -> unit) -> ProcessTable,
            tickCount: unit -> int64
        ) =
        let gate, order = Lock(), Lock()
        let subscriptions = HashSet<Subscriber>()
        let mutable meta = initial

        let mutable seqNo = writer.LastSeq

        let mutable pending: Map<string, ApprovalRequest * TaskCompletionSource<ApprovalDecision>> =
            Map.empty

        let mutable children: Map<SessionId, ActiveChildSummary * ChildControl> = Map.empty

        let sharedBase = Path.Combine(home, "shared")
        let shared = Path.Combine(sharedBase, Storage.safeName initial.id)

        let writableDir id =
            Path.Combine(shared, if id = initial.id then "root" else Storage.safeName id)

        do
            Config.ensurePrivateDir sharedBase
            Config.ensurePrivateDir shared
            Config.ensurePrivateDir (writableDir initial.id)

        let inboxes = Dictionary<SessionId, Notifications.Inbox>()
        let mutable noticeSeq = 0L
        let mutable current: Run option = None
        let sharedIds = HashSet<string>()
        let scopedIds = HashSet<string>()

        let mutable questions: Map<string, QuestionRequest * TaskCompletionSource<Result<string, string>>> =
            Map.empty

        let mutable prefix: Lazy<string> option = None
        // Only the active root run reads or replaces this transient measurement.
        let anchor: UsageAnchor option ref = ref None

        let mutable side: (CancellationTokenSource * TaskCompletionSource<unit>) option =
            None

        let files = Path.Combine(writer.SessionDir, "files")
        let mcp = new McpManager(config, files, home)
        let tracker = ModifiedTracker()
        let dirtyFiles = Agents.cachedGitDirtyFiles tracker hostEnv
        let gitFiles = Agents.cachedGitFiles tracker hostEnv
        let mutable closing = false
        let mutable lastActivity = tickCount ()

        let touch () =
            Volatile.Write(&lastActivity, tickCount ())

        let status () =
            sessionStatus (current.IsSome || side.IsSome) pending

        let unregister (s: Subscriber) =
            Sync.withLock gate (fun () ->
                if subscriptions.Remove s then
                    touch ())

            s.Close()

        // Serialize publications, including mutations that determine snapshot boundaries.
        // Subscriber queues are always written after releasing the session lock.
        let change update =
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

                result)

        let readInputs (run: Run) =
            let mutable input = Unchecked.defaultof<Input>

            [
                while run.steer.Reader.TryRead(&input) do
                    yield input
            ]

        let rootOnline () =
            current
            |> Option.exists (fun r -> not r.cts.IsCancellationRequested && not r.steer.Reader.Completion.IsCompleted)

        let activeChildren () =
            [ for info, _ in children.Values -> info ]

        let scopedProcesses () =
            current |> Option.bind _.scopedProcesses

        // Track publication separately from process completion. An exit may be waiting
        // to take the session lock when a snapshot or run cleanup observes the table.
        let processChange (scope: RunId option) event =
            change (fun () ->
                if scope.IsSome && scope <> Option.map (fun (r: Run) -> r.runId) current then
                    (), []
                else
                    let ids = if scope.IsSome then scopedIds else sharedIds
                    touch ()

                    match event with
                    | ProcessChange.Started p ->
                        ids.Add p.procId |> ignore
                        (), [ ServerEvent.ProcStarted p ]
                    | ProcessChange.Stopped id ->
                        ids.Remove id |> ignore
                        (), [ ServerEvent.ProcStopped id ])

        let processes = createProcesses (processChange None)

        let activeProcs () =
            let visible (table: ProcessTable) (ids: HashSet<string>) =
                table.ListActive() |> List.filter (fun p -> ids.Contains p.procId)

            let shared = visible processes sharedIds

            match scopedProcesses () with
            | None -> shared
            | Some table -> List.append (visible table scopedIds) shared

        let active () =
            current.IsSome
            || side.IsSome
            || not pending.IsEmpty
            || not children.IsEmpty
            || sharedIds.Count > 0
            || not questions.IsEmpty
            || writer.HasPendingWrites

        let capture subscriber =
            Sync.withLock gate (fun () ->
                if closing then
                    raise (ObjectDisposedException meta.id)

                subscriber |> Option.iter (fun s -> subscriptions.Add s |> ignore)

                {
                    meta = meta
                    snapshotSeq = seqNo
                    status = status ()
                    activeRunId = current |> Option.map _.runId
                    pendingApprovals = pending |> Map.map (fun _ (req, _) -> req)
                    activeChildren = activeChildren ()
                    activeProcs = activeProcs ()
                    pendingQuestions = questions |> Map.map (fun _ (req, _) -> req)
                    entries = []
                    latestNote = None
                })

        let snapshot afterSeq (live: HistorySnapshot) =
            // A concurrent rewind can follow the captured watermark.
            writer.Entries()
            |> List.takeWhile (fun e -> e.seq <= live.snapshotSeq)
            |> projectHistory afterSeq live

        member _.Shared = shared
        member _.WritableDir id = writableDir id
        member _.ChildIndex = childIndex
        member _.Writer = writer
        member _.Meta = Sync.withLock gate (fun () -> meta)
        member _.Summary = Sync.withLock gate (fun () -> { meta = meta; status = status () })
        member _.Processes = processes

        member _.NewProcesses runId =
            createProcesses (processChange (Some runId))

        member _.KillProcess id =
            let table =
                Sync.withLock gate (fun () ->
                    if scopedIds.Contains id then
                        scopedProcesses () |> Option.defaultValue processes
                    else
                        processes)

            table.Kill(id, 200)

        member _.Mcp = mcp
        member _.Env = env
        member _.Tracker = tracker
        member _.DirtyFiles = dirtyFiles
        member _.GitFiles = gitFiles
        member _.Files = files

        member _.Active = Sync.withLock gate active

        member _.Touch() = Sync.withLock gate touch

        member _.LastActivity = Volatile.Read &lastActivity

        member _.IdleFor ttl =
            Sync.withLock gate (fun () ->
                not closing
                && tickCount () - lastActivity >= ttl
                && subscriptions.Count = 0
                && not (active ()))

        member _.ActiveRunId = Sync.withLock gate (fun () -> current |> Option.map _.runId)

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
                            touch ()
                            (), [])

                        joined.SetResult()
            }

        member _.Update next =
            match next with
            | Error reason -> CommandReply.Refused reason
            | Ok(value: SessionMeta) ->
                let updated =
                    { value with
                        updatedAt = DateTimeOffset.UtcNow
                    }

                writer.WriteMeta updated

                change (fun () ->
                    meta <- updated
                    prefix <- None
                    CommandReply.Accepted, [ ServerEvent.MetadataChanged meta ])

        member _.Anchor = anchor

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

        member _.Subscribe(afterSeq, local, ct: CancellationToken, token: CancellationToken) =
            let linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token)
            let s = Subscriber local

            let live, cancel =
                try
                    // A disposed source can silently decline a registration on .NET.
                    let check (t: CancellationToken) =
                        if t.CanBeCanceled then
                            use registration = t.Register(fun () -> ())

                            if not registration.Token.CanBeCanceled && not t.IsCancellationRequested then
                                raise (ObjectDisposedException(nameof CancellationTokenSource))

                    check ct

                    if token <> ct then
                        check token

                    let live = capture (Some s)
                    live, linked.Token.Register(fun () -> unregister s)
                with _ ->
                    unregister s
                    linked.Dispose()
                    reraise ()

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
                                    | Some(ServerEvent.EntryCommitted entry) when entry.seq <= live.snapshotSeq -> ()
                                    | Some event ->
                                        value <- event
                                        ready <- true
                                        reading <- false

                                return ready
                        }
                    )
            }

        member _.Emit event = change (fun () -> (), [ event ])

        member _.Append event =
            writer.Append(
                event,
                fun entry commit ->
                    change (fun () ->
                        commit ()
                        seqNo <- entry.seq
                        (), [ ServerEvent.EntryCommitted entry ])
            )

        member _.Peers() =
            Sync.withLock gate (fun () ->
                [
                    if rootOnline () then
                        yield initial.id, "root", None, writableDir initial.id
                    for info, control in children.Values do
                        if control.Online then
                            yield info.sessionId, info.name, Some info.parentId, writableDir info.sessionId
                ])

        member _.Notify senderId target path summary =
            match target with
            | NotificationTarget.All when senderId <> initial.id -> Error "Only root may notify @all."
            | NotificationTarget.Session id when id = senderId -> Error "Cannot notify yourself."
            | NotificationTarget.All
            | NotificationTarget.Session _ ->
                Sync.withLock gate (fun () ->
                    noticeSeq <- noticeSeq + 1L

                    let notice =
                        {
                            seq = noticeSeq
                            senderId = senderId
                            path = path
                            summary = summary
                        }

                    let deliver id =
                        let inbox =
                            match inboxes.TryGetValue id with
                            | true, inbox -> inbox
                            | false, _ ->
                                let inbox = Notifications.Inbox()
                                inboxes.Add(id, inbox)
                                inbox

                        Notifications.enqueue inbox notice

                    match target with
                    | NotificationTarget.All ->
                        let mutable delivered, full = 0, 0

                        for info, control in children.Values do
                            if control.Online then
                                match deliver info.sessionId with
                                | NotificationStatus.Delivered -> delivered <- delivered + 1
                                | NotificationStatus.QueueFull -> full <- full + 1
                                | NotificationStatus.Offline -> ()

                        Ok(noticeSeq, NotificationReceipt.Broadcast(delivered, full))
                    | NotificationTarget.Session target ->
                        let online =
                            if target = initial.id then
                                rootOnline ()
                            else
                                children.TryFind target |> Option.exists (fun (_, control) -> control.Online)

                        let status =
                            if online then
                                deliver target
                            else
                                NotificationStatus.Offline

                        Ok(noticeSeq, NotificationReceipt.Direct status))

        // Drained into the receiver's history only when consumed before a model turn.
        member _.DrainNotices id =
            let mutable inbox = Unchecked.defaultof<Notifications.Inbox>

            if Sync.withLock gate (fun () -> inboxes.Remove(id, &inbox)) then
                Notifications.drain inbox
            else
                []

        member _.Child (m: SessionMeta) control =
            Config.ensurePrivateDir (writableDir m.id)

            change (fun () ->
                let info =
                    {
                        name = agentName m
                        sessionId = m.id
                        parentId = Option.get m.parentId
                    }

                children <- children.Add(m.id, (info, control))
                (), [ ServerEvent.ChildStarted info ])

        member _.RemoveChild id =
            change (fun () ->
                inboxes.Remove id |> ignore

                if children.ContainsKey id then
                    children <- children.Remove id
                    (), [ ServerEvent.ChildStopped id ]
                else
                    (), [])

        member _.FindChild id =
            Sync.withLock gate (fun () -> children.TryFind id)

        member _.RequestQuestion(req: QuestionRequest, approvalTtl: TimeSpan option, ct: CancellationToken) =
            task {
                let id = req.questionId

                let reply =
                    TaskCompletionSource<Result<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

                let admitted =
                    change (fun () ->
                        ct.ThrowIfCancellationRequested()

                        match current with
                        | Some run when
                            run.interactive
                            && not run.cts.IsCancellationRequested
                            && not (questions.ContainsKey id)
                            && questions.Count < 64
                            ->
                            questions <- questions.Add(id, (req, reply))
                            true, [ ServerEvent.QuestionRequired req ]
                        | Some _
                        | None -> false, [])

                if not admitted then
                    return Error "Question unavailable."
                else
                    let resolve complete =
                        change (fun () ->
                            if complete () then
                                questions <- questions.Remove id
                                (), [ ServerEvent.QuestionResolved id ]
                            else
                                (), [])

                    let expire _ =
                        resolve (fun () -> reply.TrySetResult(Error "Unattended question TTL expired."))

                    use _cancel = ct.Register(fun () -> resolve (fun () -> reply.TrySetCanceled ct))

                    use _timer: IDisposable | null =
                        match approvalTtl with
                        | Some ttl -> new Timer(expire, (null: objnull), ttl, Timeout.InfiniteTimeSpan)
                        | None -> null

                    return! reply.Task
            }

        member _.AnswerQuestion(id, answer) =
            change (fun () ->
                match questions.TryFind id with
                | None -> CommandReply.Refused "No such pending question.", []
                | Some _ when String.IsNullOrWhiteSpace answer -> CommandReply.Refused "Answer required.", []
                | Some(_, reply) ->
                    questions <- questions.Remove id
                    reply.SetResult(Ok answer)
                    CommandReply.Accepted, [ ServerEvent.QuestionResolved id ])

        member _.Approve(id, decision) =
            Sync.withLock gate (fun () ->
                match pending.TryFind id with
                | Some(_, tcs) when tcs.TrySetResult decision -> CommandReply.Accepted
                | _ -> CommandReply.Refused "No such pending approval.")

        member _.Ask (run: Run) (m: SessionMeta) (call: ToolCall) reason (ct: CancellationToken) =
            task {
                let deny text = Error(Tools.error text)

                if not run.interactive then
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
                            runId = run.runId
                            sessionId = m.id
                            agentName = agentName m
                            callId = call.id
                            toolName = call.name
                            action = call.args
                            reason = reason
                        }

                    let expire _ =
                        tcs.TrySetResult(Deny(Some "Unattended approval TTL expired.")) |> ignore

                    change (fun () ->
                        ct.ThrowIfCancellationRequested()
                        pending <- pending.Add(id, (req, tcs))
                        (), [ ServerEvent.ApprovalRequired req ])

                    try
                        use _reg = ct.Register(fun () -> tcs.TrySetCanceled ct |> ignore)

                        use _timer: IDisposable | null =
                            match run.approvalTtl with
                            | Some ttl -> new Timer(expire, (null: objnull), ttl, Timeout.InfiniteTimeSpan)
                            | None -> null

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
                current <- Some run
                (), [])

        member _.TryWrite input =
            Sync.withLock gate (fun () ->
                match current with
                | Some r when r.interactive && not r.cts.IsCancellationRequested ->
                    if r.steer.Writer.TryWrite input then
                        Delivery.Accepted
                    elif r.steer.Reader.Completion.IsCompleted then
                        Delivery.Closed
                    else
                        Delivery.QueueFull
                | Some _
                | None -> Delivery.Closed)

        member _.Cancel() =
            Sync.withLock gate (fun () ->
                current |> Option.iter (fun run -> Sync.observeFault (run.cts.CancelAsync()))
                side |> Option.iter (fun (cts, _) -> Sync.observeFault (cts.CancelAsync())))

        member _.CancelRun runId =
            Sync.withLock gate (fun () ->
                match current with
                | Some run when run.runId = runId ->
                    Sync.observeFault (run.cts.CancelAsync())
                    CommandReply.Accepted
                | Some _
                | None -> CommandReply.Refused "Run not active.")

        member _.Drain(run: Run, mode) =
            Sync.withLock gate (fun () ->
                let inputs = readInputs run

                if mode = DrainMode.FinishIfEmpty && inputs.IsEmpty then
                    run.steer.Writer.TryComplete() |> ignore

                inputs)

        member this.Finish(run: Run, outcome: Outcome, spentTokens, remember) =
            task {
                let queued =
                    Sync.withLock gate (fun () ->
                        run.steer.Writer.TryComplete() |> ignore
                        readInputs run)

                let mutable final = outcome

                try
                    do! settleInputs writer this.Append id queued
                // boundary: report journal failure and release waiters even if settlement fails.
                with ex ->
                    final <- Outcome.Failed ex.Message

                let result =
                    {
                        runId = run.runId
                        outcome = final
                        spentTokens = spentTokens
                    }
                // Cache before clearing current. Never acquire the registry under a session lock.
                remember result

                change (fun () ->
                    current <- None
                    inboxes.Clear()
                    touch ()
                    let completed = ServerEvent.Completed result

                    let events =
                        [
                            for id in scopedIds do
                                yield ServerEvent.ProcStopped id
                            for KeyValue(id, (_, reply)) in questions do
                                reply.TrySetCanceled() |> ignore
                                yield ServerEvent.QuestionResolved id
                            yield completed
                        ]

                    scopedIds.Clear()
                    questions <- Map.empty

                    match final with
                    | Outcome.Failed e -> (), ServerEvent.Error e :: events
                    | Outcome.Finished _
                    | Outcome.NeedsUser _
                    | Outcome.Cancelled
                    | Outcome.Exhausted -> (), events)

                run.completion.TrySetResult result |> ignore
            }

        member this.Stop() =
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

                // Stop admitting writes and finish all publications. The engine still owns
                // the writer lease until it has hidden the session or cleaned its checkout.
                try
                    use _mcp = mcp
                    do! processes.DisposeAsync()
                    do! writer.Drain()
                finally
                    for s in subs do
                        unregister s
            }

    let systemPrefix home (session: Session) (meta: SessionMeta) catalog =
        let pinned scope =
            Memory.read home scope |> Result.map _.content |> Result.defaultValue ""

        let directories =
            let project =
                match Workspace.gitAncestors meta.cwd with
                | [] -> [ meta.cwd ]
                | dirs -> dirs

            if List.contains home project then
                project
            else
                home :: project

        // readText already terminates complete lines. Concatenating directly keeps separators
        // inside the combined byte budget and preserves the outer-to-inner order.
        let instructions =
            let mutable remaining = 65536
            let mutable truncated = false
            let buffer = StringBuilder()

            for dir in directories do
                if remaining > 0 && not truncated then
                    let path = Path.GetRelativePath("/", Path.Combine(dir, "AGENTS.md"))

                    match Workspace.readText "/" path None None remaining with
                    | Error _ -> ()
                    | Ok slice ->
                        remaining <- remaining - Encoding.UTF8.GetByteCount slice.text
                        truncated <- slice.truncated
                        buffer.Append slice.text |> ignore

            buffer.ToString()

        [
            $"You are Galatea, a coding agent. Workspace: {meta.cwd}. Your session ID: {meta.id}."
            $"Read shared artifacts under $GALATEA_SHARED ({session.Shared}). Your directory is $GALATEA_SHARED_DIR ({session.WritableDir meta.id})."
            if meta.readOnly then
                "Read-only plan mode."
            else
                "Publish shared files with edit only under $GALATEA_SHARED_DIR. No secrets or raw logs."
            "Use agent(op=peers) for online session IDs and paths. agent(op=notify, target, path, summary) takes a session ID or, for root only, @all. Notices appear once at the next inference and never wake agents."
            for path, ro in meta.addDirs do
                $"Additional directory: {path} (read-only: {ro})"
            instructions
            Catalog.renderCatalogIndex catalog
            for t: CatalogEntry in catalog do
                if t.kind = CatalogKind.Agent && Some t.name = meta.template then
                    t.body
            pinned MemoryScope.User
            pinned (MemoryScope.Project(Memory.projectIdForWorkspace meta.cwd))
        ]
        |> String.concat "\n"

    let rec descendants (all: SessionMeta list) (root: SessionMeta) =
        [
            for child in all do
                if child.role = SessionRole.Child && child.parentId = Some root.id then
                    yield! descendants all child
                    yield child
        ]

    let setting config (m: SessionMeta) =
        function
        | Setting.Plan enabled -> Ok { m with readOnly = enabled }
        | Setting.Model model ->
            if config.models |> List.exists (fun x -> x.name = model) then
                Ok { m with model = model }
            else
                Error "Unknown model."
        | Setting.Autonomy mode -> Ok { m with autonomy = mode }
        | Setting.AddDir(path, ro) ->
            Agents.directory m.cwd path
            |> Result.map (fun path ->
                { m with
                    addDirs = (path, ro) :: List.filter (fst >> (<>) path) m.addDirs
                })

    let mediaFile (s: Session) (id: string) =
        if not (Guid.TryParseExact(id, "N") |> fst) then
            invalidArg "fileId" "Invalid image ID."

        Storage.openRegular (Path.Combine(s.Files, Storage.safeName id)) FileAccess.Read false

    let validateMedia (s: Session) (media: MediaRef list) =
        let mutable total = 0L

        let count (m: MediaRef) =
            if m.bytes <= 0L then
                invalidArg "media" "Invalid media reference."

            if m.bytes > int64 MediaRef.maxWindowBytes - total then
                invalidArg "media" "Conversation images exceed 16 MiB."

            total <- Checked.(+) total m.bytes

        for m in media do
            use file = mediaFile s m.fileId

            if file.Length <> m.bytes || not (MediaRef.supportedMime m.mimeType) then
                invalidArg "media" "Invalid media reference."

            count m

        // Compaction can drop settled turns, but must retain this entire tail.
        let path = History.activePath (s.Writer.Entries())
        let cut = History.settledCutpoints path |> List.tryLast |> Option.defaultValue 0L

        for entry in path do
            if entry.seq > cut then
                match entry.event with
                | Event.Input(_, _, images)
                | Event.ToolResult { output = { images = images } } -> List.iter count images
                | Event.ModelTurn _
                | Event.Compaction _
                | Event.Rewind _ -> ()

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

                    match! loop.ports.summarize ctx (List.map toolSpec loop.tools) ct with
                    | Error(InferError.CompactAndRetry _) -> return Outcome.Failed "Cannot compact a summary."
                    | Error(InferError.ContextLimit e | InferError.Other e) -> return Outcome.Failed e
                    | Ok(text, usage) ->
                        Option.iter loop.ports.recordSpend usage
                        let text = History.carryNote (List.rev path) n text
                        let! _ = loop.ports.append (Event.Compaction(n, text, usage))
                        return Outcome.Finished text
        }

    let visibleText blocks =
        blocks
        |> List.choose (function
            | ContentBlock.Text t -> Some t
            | ContentBlock.Opaque _ -> None)
        |> String.concat ""

    let corrected (loop: LoopConfig) (correctionPorts: Ports) (drainSteerOnly: unit -> Input list) history check ct =
        task {
            let mutable needsCorrection = false

            let append event =
                match event with
                | Event.ModelTurn(TurnContent.FinalText blocks, _) ->
                    needsCorrection <- not (check (visibleText blocks))
                | Event.ModelTurn _
                | Event.Input _
                | Event.ToolResult _
                | Event.Compaction _
                | Event.Rewind _ -> ()

                loop.ports.append event

            // A queued steer takes precedence over correction without letting notices bypass the tool-free retry.
            let drain mode =
                if needsCorrection then
                    drainSteerOnly ()
                else
                    loop.ports.drainInputs mode

            let first =
                { loop with
                    ports.append = append
                    ports.drainInputs = drain
                }

            let! outcome = Loop.run first (history ()) ct

            match outcome with
            | Outcome.Finished _ when needsCorrection ->
                let correction =
                    "Return only valid JSON satisfying the requested schema. Correct the preceding answer."

                let drain mode =
                    let inputs = loop.ports.drainInputs mode

                    match mode with
                    | DrainMode.Continue -> (Notice, correction, []) :: inputs
                    | DrainMode.FinishIfEmpty -> inputs

                let retry =
                    { loop with
                        tools = []
                        maxSteps = 1
                        ports =
                            { correctionPorts with
                                drainInputs = drain
                            }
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
            | Outcome.Finished _
            | Outcome.Failed _
            | Outcome.Cancelled
            | Outcome.NeedsUser _
            | Outcome.Exhausted -> return outcome
        }

open Runtime

[<Sealed; NoEquality; NoComparison>]
type SessionEngine
    internal (home: string, config: AppConfig, fetch, ?tickCount, ?createProcesses, ?idleTtl, ?sandboxProbe) =
    do UnixFileStatus.raiseOpenFileLimit ()


    let sandbox = defaultArg sandboxProbe Process.sandboxProbe
    do sandbox.Force() |> ignore

    let createProcesses =
        defaultArg createProcesses (fun changed -> new ProcessTable(onChanged = changed, config = config))

    let home = HostPaths.resolveRealPath home |> get

    let catalogFor = Catalog.cachedLoader home

    let hostEnv =
        let env = Config.currentLaunchEnv ()
        let paths = defaultArg (Map.tryFind "PATH" env) "/usr/bin:/bin"
        env.Add("PATH", paths.Split(':') |> Array.filter Path.IsPathFullyQualified |> String.concat ":")

    let registry = Lock()
    let sessions = Dictionary<SessionId, Session>()
    let admissions = Dictionary<SessionId, SemaphoreSlim * int * bool>()
    let deleting = HashSet<SessionId>()

    // Ordered by completion, independent of the lifetime of loaded sessions. Guarded by registry.
    let completedRuns =
        OrderedDictionary<struct (SessionId * RunId), struct (int64 * int * RunResult)>()

    let tickCount = defaultArg tickCount (fun () -> Environment.TickCount64)

    let idleMs =
        let ttl = defaultArg idleTtl (TimeSpan.FromMinutes 5.)

        if ttl <= TimeSpan.Zero then
            invalidArg "idleTtl" "Expected a positive idle TTL."

        int64 (Math.Ceiling ttl.TotalMilliseconds)

    let mutable completedBytes = 0
    let byteLimit = 16 * 1024 * 1024

    let removeResult index =
        let struct (_, bytes, _) = completedRuns.GetAt(index).Value
        completedBytes <- completedBytes - bytes
        completedRuns.RemoveAt index

    let trimResults now =
        let expired () =
            let struct (at, _, _) = completedRuns.GetAt(0).Value
            now - at >= 600_000L

        while completedRuns.Count > 0
              && (completedRuns.Count > 256 || completedBytes > byteLimit || expired ()) do
            removeResult 0

    let remember id (result: RunResult) =
        let bytes =
            match result.outcome with
            | Outcome.Finished text
            | Outcome.NeedsUser text
            | Outcome.Failed text -> Encoding.UTF8.GetByteCount text
            | Outcome.Exhausted
            | Outcome.Cancelled -> 0

        Sync.withLock registry (fun () ->
            let now = tickCount ()

            if bytes <= byteLimit && not (deleting.Contains id) then
                completedRuns.Add(struct (id, result.runId), struct (now, bytes, result))
                completedBytes <- completedBytes + bytes

            trimResults now)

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

    let ensure () =
        if draining then
            raise (InvalidOperationException "Engine is draining.")

    let count () =
        let mutable active = creating + deleting.Count

        for _, users, sweeping in admissions.Values do
            if not sweeping || users > 1 then
                active <- active + 1

        for KeyValue(id, s) in sessions do
            if not (admissions.ContainsKey id) && s.Active then
                active <- active + 1

        active

    // Count the owner and all waiters. A sweep owns the gate even if its last
    // waiter cancels, but the sweep itself is not client activity.
    let reserve id sweeping =
        admissions.Add(id, (new SemaphoreSlim(0, 1), 1, sweeping))

    let release id acquired =
        Sync.withLock registry (fun () ->
            let gate, users, sweeping = admissions[id]

            if users = 1 then
                admissions.Remove id |> ignore
                gate.Dispose()
            else
                admissions[id] <- gate, users - 1, sweeping && not acquired

                if acquired then
                    gate.Release() |> ignore

            finishChanges ())

    let acquire id (ct: CancellationToken) =
        ct.ThrowIfCancellationRequested()

        let wait =
            Sync.withLock registry (fun () ->
                ensure ()

                match admissions.TryGetValue id with
                | true, (gate, users, sweeping) ->
                    admissions[id] <- gate, users + 1, sweeping
                    Some gate
                | _ ->
                    reserve id false
                    None)

        let mutable acquired = wait.IsNone

        try
            match wait with
            | Some gate ->
                gate.Wait ct
                acquired <- true
                Sync.withLock registry ensure
            | None -> ()

            ct.ThrowIfCancellationRequested()
        with _ ->
            // boundary: failed admission must release its reservation, including cancelled waiters.
            release id acquired
            reraise ()

    let admit id ct action =
        acquire id ct

        try
            action ()
        finally
            release id true

    let register env (writer: SessionWriter) (m: SessionMeta) children =
        let index = Agents.childIndex home m.id children

        let session =
            Session(home, config, hostEnv, writer, m, index, env, createProcesses, tickCount)

        Sync.withLock registry (fun () -> sessions.Add(m.id, session))
        session

    let load id env =
        let writer, meta =
            SessionWriter.OpenExistingOrThrow(home, id, expectedRole = SessionRole.Root)

        try
            register env writer meta None
        with _ ->
            // boundary: an existing session remains published if it cannot be loaded.
            (writer :> IDisposable).Dispose()
            reraise ()

    let registerNew env (meta: SessionMeta) ct =
        task {
            let rollback () =
                match meta.worktree with
                | Some tree -> Agents.rollbackWorktree home tree hostEnv :> Task
                | None -> Task.CompletedTask

            let mutable admitted = false
            let mutable fresh = None

            try
                try
                    acquire meta.id ct
                    admitted <- true
                    let writer = SessionWriter.Create(home, meta) |> get
                    fresh <- Some writer
                    // A newly created root has no descendants before this writer lease.
                    return register env writer meta (Some(ChildIndex()))
                with ex ->
                    // boundary: hide the new session before removing its checkout. If hiding
                    // fails, preserve the checkout. Hold admission and flock through rollback.
                    match fresh with
                    | None -> do! rollback ()
                    | Some writer ->
                        use _lease = writer :> IAsyncDisposable
                        do! writer.Drain()
                        let hidden = writer.StageDelete(home, [])

                        try
                            do! rollback ()
                        finally
                            Directory.Delete(hidden, true)

                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
                    return Unchecked.defaultof<Session>
            finally
                if admitted then
                    release meta.id true
        }

    let access id ct recoverFaulted cold action =
        admit id ct (fun () ->
            let existing =
                Sync.withLock registry (fun () ->
                    ensure ()

                    if deleting.Contains id then
                        raise (SessionErrorException(SessionErrorKind.Deleting, "Session is being deleted."))

                    sessions.TryGetValue id)

            match existing with
            | true, s when recoverFaulted && s.Writer.IsFaulted ->
                // Keep the run visible until Stop publishes its result and the writer releases its lease.
                s.Cancel()

                let close =
                    backgroundTask {
                        use _writer = s.Writer :> IAsyncDisposable
                        do! s.Stop()
                    }

                try
                    close.GetAwaiter().GetResult()
                finally
                    Sync.withLock registry (fun () -> sessions.Remove id |> ignore)

                Sync.withLock registry ensure
                action (load id s.Env)
            | true, s -> action s
            | false, _ -> cold ())

    let withSession id ct recoverFaulted action =
        let run (s: Session) =
            s.Touch()
            action s

        access id ct recoverFaulted (fun () -> run (load id hostEnv)) run

    let readSession id ct cold live =
        access id ct true (fun () -> Journal.readRoot home id |> cold) live
        |> Task.FromResult

    let subscribe id afterSeq local ct =
        { new IAsyncEnumerable<ServerEvent> with
            member _.GetAsyncEnumerator token =
                withSession id ct true (fun s -> s.Subscribe(afterSeq, local, ct, token))
        }

    let charged (usage: Usage) =
        let n = usage.input + usage.output
        Interlocked.Add(&spent, n) |> ignore
        n

    let globalBudgetAllows pending =
        config.budgetTokens
        |> Option.forall (fun limit -> pending < limit - Interlocked.Read(&spent))

    let start (s: Session) turn approvalTtl cleanupProcessesOnExit (ct: CancellationToken) =
        let input, headless =
            match turn with
            | Interactive input -> Some input, None
            | Headless req -> Some(User, req.prompt, req.media), Some req
            | ManualCompact _ -> None, None

        input |> Option.iter (fun (_, _, media) -> validateMedia s media)
        let cts = CancellationTokenSource.CreateLinkedTokenSource ct
        headless |> Option.bind _.maxTime |> Option.iter cts.CancelAfter
        let token = cts.Token

        let runId = Guid.NewGuid().ToString "N"

        let run =
            {
                runId = runId
                approvalTtl = approvalTtl
                scopedProcesses =
                    if cleanupProcessesOnExit then
                        Some(s.NewProcesses runId)
                    else
                        None
                cts = cts
                steer = Channel.CreateBounded<Input>(Agents.steerCapacity)
                completion = TaskCompletionSource<RunResult>(TaskCreationOptions.RunContinuationsAsynchronously)
                interactive = turn.IsInteractive
            }

        let mutable prompt =
            if run.interactive then
                input |> Option.iter (fun value -> run.steer.Writer.TryWrite value |> ignore)
                None
            else
                input

        let mutable cost = 0L

        let record u =
            Interlocked.Add(&cost, charged u) |> ignore

        let maxTokens = headless |> Option.bind _.maxTokens

        let canContinue pending =
            globalBudgetAllows pending
            && maxTokens |> Option.forall (fun cap -> pending < cap - Interlocked.Read(&cost))

        let budget () =
            if not (canContinue 0L) then
                BudgetStatus.Exhausted
            else
                BudgetStatus.Ok

        let root = s.Meta
        let schema = headless |> Option.bind _.jsonSchema
        let validation = schema |> Option.map JsonSchema.compile

        let notice text : Input = Notice, text, []

        let drain id control includeNotices mode =
            let pending =
                match mode with
                | DrainMode.Continue when includeNotices -> s.DrainNotices id
                | DrainMode.Continue
                | DrainMode.FinishIfEmpty -> []

            let inputs =
                match control with
                | Some(child: ChildControl) -> child.Drain mode |> List.map notice
                | None ->
                    let inputs = s.Drain(run, mode)

                    match prompt with
                    | None -> inputs
                    | Some value ->
                        prompt <- None
                        value :: inputs

            if pending.IsEmpty then inputs else inputs @ pending

        // A struct tuple keeps the recursive callback a single argument after F# optimization.
        let rec drive
            struct (depth: int, meta: SessionMeta, writer: SessionWriter, procs: ProcessTable,
                    control: ChildControl option, ct: CancellationToken)
            : Task<Outcome> =
            task {
                let files = Path.Combine(writer.SessionDir, "files")
                let name = agentName meta
                let catalog = catalogFor meta.cwd

                let prefix () = systemPrefix home s meta catalog

                let prefix =
                    if depth > 0 then
                        prefix ()
                    else
                        let pinned = s.Prefix prefix

                        match schema with
                        | None -> pinned
                        | Some json -> pinned + "\nReturn a final JSON answer matching this schema: " + json

                let history = writer.Entries

                let child (m: SessionMeta) childControl childToken : Task<Outcome> =
                    task {
                        let w, stored =
                            SessionWriter.OpenExistingOrThrow(home, m.id, expectedRole = SessionRole.Child)

                        use _w = w :> IAsyncDisposable

                        if
                            stored.parentId <> Some meta.id
                            || stored.childName <> m.childName
                            || stored.cwd <> m.cwd
                        then
                            raise (IOException "Child metadata mismatch.")

                        let childMeta =
                            { stored with
                                readOnly = stored.readOnly || m.readOnly
                                autonomy = Autonomy.restrict m.autonomy stored.autonomy
                                addDirs = m.addDirs
                            }

                        let p = new ProcessTable(config = config)
                        use _p = p :> IAsyncDisposable

                        return! drive struct (depth + 1, childMeta, w, p, Some childControl, childToken)
                    }

                let agents =
                    new AgentTree(
                        home,
                        hostEnv,
                        meta,
                        depth,
                        catalog,
                        child,
                        s.Child,
                        s.RemoveChild,
                        ct,
                        index = s.ChildIndex
                    )

                use _stop = Sync.onDisposeAsync (fun () -> agents.StopAndDisposeControlsAsync())

                let emit delta =
                    s.Emit(ServerEvent.Delta(run.runId, meta.id, name, delta))

                let opts =
                    { Providers.options files with
                        onPartialUsage = Some record
                        canContinue = Some canContinue
                        model = Some meta.model
                        sessionId = Some meta.id
                        emitDelta = emit
                        fallbackModels = headless |> Option.map _.fallbackModels |> Option.defaultValue []
                        jsonSchema = if depth = 0 then schema else None
                    }

                let bindings: Tools.Bindings =
                    {
                        meta = meta
                        depth = depth
                        tracker = s.Tracker
                        hostEnv = hostEnv
                        shellEnv = s.Env
                        processes = procs
                        agents = agents
                        mcp = s.Mcp
                        peers = s.Peers
                        notify = s.Notify meta.id
                        approve = s.Ask run meta
                        searchCandidates = s.GitFiles token
                        askUser =
                            fun _ prompt options ct ->
                                task {
                                    if depth > 0 then
                                        return Tools.error "Root-only tool."
                                    elif not run.interactive then
                                        return ToolExecution.NeedsUser prompt
                                    else
                                        let req =
                                            {
                                                questionId = Guid.NewGuid().ToString "N"
                                                sessionId = meta.id
                                                agentName = name
                                                prompt = prompt
                                                options = options
                                            }

                                        let! response = s.RequestQuestion(req, run.approvalTtl, ct)
                                        ct.ThrowIfCancellationRequested()
                                        return Tools.result response
                                }
                        fetch = fetch
                        spill = fun id data -> task { let! _ = writer.WriteFileAtomic id data in return id }
                        review =
                            {
                                home = home
                                workspaceRoot = meta.cwd
                                addDirs = meta.addDirs
                                sharedDir = s.Shared
                                writableDir = s.WritableDir meta.id
                                callerIsSubAgent = depth > 0
                                readOnly = meta.readOnly
                                activeProcs = procs.ListActive
                                rootEntries = s.Writer.Entries
                                modifiedFiles = s.Tracker.Snapshot
                                gitDirtyFiles = s.DirtyFiles token meta.cwd
                                filesDir = files
                                auditGate = writer.AuditGate
                                config =
                                    { config with
                                        defaultModel = Some meta.model
                                    }
                                sandbox = sandbox.Value
                                ptySafe = Sandbox.checkPty
                                reviewSemaphore = reviewer
                                dispatcher = dispatcher
                                recordSpend = record
                                canContinue = canContinue
                            }
                    }

                let anchor = if depth = 0 then s.Anchor else ref None
                let mutable served = None
                let tools = Tools.build bindings

                // Only a server call replayed by the next request can block queued prompts.
                let anthropicScope =
                    lazy
                        (dispatcher.TargetScope opts prefix (List.map toolSpec tools)
                         |> Option.filter (fun scope ->
                             config.providers
                             |> List.exists (fun p -> p.name = scope.provider && p.kind = ProviderKind.Anthropic)))

                let mutable waiting =
                    lazy (Anthropic.hasPendingServerTool anthropicScope.Value (history ()))

                let mutable deferred = false

                let drainInputs mode =
                    match mode with
                    | DrainMode.Continue when waiting.Value ->
                        deferred <- true
                        []
                    | DrainMode.FinishIfEmpty when deferred ->
                        deferred <- false

                        match s.DrainNotices meta.id with
                        | [] -> drain meta.id control false mode
                        | notices -> drain meta.id control false DrainMode.Continue @ notices
                    | DrainMode.Continue
                    | DrainMode.FinishIfEmpty ->
                        deferred <- false
                        drain meta.id control true mode

                let append event =
                    task {
                        let! entry = if depth = 0 then s.Append event else writer.Append event

                        match event with
                        | Event.ModelTurn _ ->
                            waiting <- lazy (Anthropic.hasPendingServerTool anthropicScope.Value [ entry ])

                            anchor.Value <-
                                served
                                |> Option.map (fun (scope, summary, tokens) ->
                                    {
                                        turnSeq = entry.seq
                                        servedScope = scope
                                        summary = summary
                                        totalTokens = tokens
                                    })

                            served <- None
                        | Event.Compaction _
                        | Event.Rewind _ ->
                            waiting <- lazy false
                            anchor.Value <- None
                        | Event.Input _ -> waiting <- lazy false
                        | Event.ToolResult _ -> ()

                        return entry
                    }

                let makePorts (defaults: InferenceOptions) =
                    // The remaining candidates belong to this step, including its summary and drop retries.
                    let mutable active = defaults
                    let mutable uncheckedFallback = false

                    let select (model: ModelConfig) rest =
                        active <-
                            { defaults with
                                model = Some model.name
                                fallbackModels = rest
                            }

                    let infer (context: Context) tools token =
                        task {
                            let checkThreshold name scope =
                                let threshold = Config.compactThreshold config name

                                if Providers.estimateTokens scope context tools > threshold then
                                    Some threshold
                                else
                                    None

                            let fallback model rest scope =
                                select model rest
                                checkThreshold model.name (Some scope)

                            // A fallback chosen for a summary has only seen the settled prefix.
                            let preflight =
                                if uncheckedFallback then
                                    uncheckedFallback <- false

                                    checkThreshold
                                        (defaultArg active.model meta.model)
                                        (dispatcher.TargetScope active prefix tools)
                                else
                                    None

                            let! response =
                                match preflight with
                                | Some threshold -> Task.FromResult(Error(InferError.CompactAndRetry threshold))
                                | None ->
                                    dispatcher.Dispatch
                                        { active with
                                            onFallback = Some fallback
                                        }
                                        false
                                        None
                                        context
                                        tools
                                        token

                            match response with
                            | Ok(value, scope, _, tokens) ->
                                active <- defaults
                                served <- tokens |> Option.map (fun total -> scope, context.summary, total)
                                return Ok value
                            | Error(InferError.Other _ as error) ->
                                active <- defaults
                                return Error error
                            | Error(InferError.CompactAndRetry _ | InferError.ContextLimit _ as error) ->
                                return Error error
                        }

                    let summarize context tools token =
                        let fallback model rest _ =
                            select model rest
                            uncheckedFallback <- true
                            None

                        Providers.summarize
                            dispatcher
                            { active with
                                onFallback = Some fallback
                            }
                            context
                            tools
                            token

                    let estimate useAnchor summary window tools =
                        let scope = dispatcher.TargetScope active prefix tools
                        UsageAnchor.estimate anchor.Value scope prefix useAnchor summary window tools

                    {
                        infer = infer
                        summarize = summarize
                        estimate = estimate
                        append = append
                        drainInputs = drainInputs
                        budgetStatus = budget
                        recordSpend = record
                        emitToolEvent = fun e -> s.Emit(ServerEvent.ToolEvent(run.runId, meta.id, name, e))
                    }

                let loop =
                    {
                        systemPrefix = prefix
                        compactAtTokens = Config.compactThreshold config meta.model
                        allowParallelTools = true
                        maxSteps = config.maxSteps
                        tools = tools
                        ports = makePorts opts
                    }

                match control with
                | Some child ->
                    // Close admission even on exceptions, before joining descendants or disposing processes.
                    use _settle =
                        Sync.onDisposeAsync (fun () -> settleInputs writer writer.Append notice (child.CloseAndDrain()))

                    return! Loop.run loop (history ()) ct
                | None ->
                    match turn with
                    | ManualCompact _ when budget () = BudgetStatus.Exhausted -> return Outcome.Exhausted
                    | ManualCompact hint -> return! compact loop (history ()) hint ct
                    | Interactive _
                    | Headless _ ->
                        match Option.bind Result.toOption validation with
                        | Some check ->
                            return!
                                corrected
                                    loop
                                    (makePorts { opts with webSearch = Some false })
                                    (fun () -> drain meta.id None false DrainMode.Continue)
                                    history
                                    check
                                    ct
                        | None -> return! Loop.run loop (history ()) ct
            }

        let execute () =
            task {
                try
                    use _scoped =
                        Sync.onDisposeAsync (fun () ->
                            match run.scopedProcesses with
                            | Some table -> table.DisposeAsync().AsTask()
                            | None -> Task.CompletedTask)

                    match validation with
                    | Some(Error e) -> return Outcome.Failed e
                    | Some(Ok _)
                    | None ->
                        match! Agents.resume home root hostEnv token with
                        | Error reason -> return Outcome.Failed reason
                        | Ok() ->
                            token.ThrowIfCancellationRequested()
                            let processes = defaultArg run.scopedProcesses s.Processes
                            return! drive struct (0, root, s.Writer, processes, None, token)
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
                let! outcome = execute ()
                do! s.Finish(run, outcome, Interlocked.Read(&cost), remember root.id)
            }

        Sync.observeFault work
        run

    let startRun id turn approvalTtl cleanupProcessesOnExit ct =
        withSession id ct true (fun s ->
            if s.Busy then
                Error "SessionBusy"
            else
                let run = start s turn approvalTtl cleanupProcessesOnExit ct
                Ok(run.runId, run.completion.Task))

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
                Context.project (s.Prefix(fun () -> systemPrefix home s m (Catalog.load home (Some m.cwd)))) path

            let opts =
                { Providers.options s.Files with
                    onPartialUsage = Some(charged >> ignore)
                    canContinue = Some globalBudgetAllows
                    model = Some m.model
                    sessionId = Some m.id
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
            | Error(InferError.CompactAndRetry _) ->
                return CommandReply.Refused "Question exceeds the fallback context."
            | Error(InferError.ContextLimit e | InferError.Other e) -> return CommandReply.Refused e
            | Ok(turn, usage) ->
                usage |> Option.iter (charged >> ignore)

                match turn with
                | TurnContent.FinalText blocks -> return CommandReply.Answer(visibleText blocks)
                | TurnContent.Refused e -> return CommandReply.Refused e
                | TurnContent.Truncated _
                | TurnContent.ToolCalls _ -> return CommandReply.Refused "Expected a complete answer."
        }

    let dispatch (s: Session) command ct =
        let accepted = Task.FromResult CommandReply.Accepted
        let refuse e = Task.FromResult(CommandReply.Refused e)
        let busy () = refuse "SessionBusy"

        let idle f = if s.Busy then busy () else f ()

        let launch turn =
            idle (fun () ->
                let run = start s turn None false CancellationToken.None
                Task.FromResult(CommandReply.Started run.runId))

        match command with
        | SessionCommand.UserInput(text, media) -> launch (Interactive(User, text, media))
        | SessionCommand.NoticeInput text ->
            let input = Notice, text, []

            match s.TryWrite input with
            | Delivery.Accepted -> accepted
            | Delivery.QueueFull -> refuse "Steering queue full."
            | Delivery.Closed -> launch (Interactive input)
        | SessionCommand.Print req -> launch (Headless req)
        | SessionCommand.Steer text ->
            match s.TryWrite(User, text, []) with
            | Delivery.Accepted -> accepted
            | Delivery.QueueFull -> refuse "Steering queue full."
            | Delivery.Closed -> refuse "No active turn accepting guidance."
        | SessionCommand.AnswerQuestion(id, answer) -> Task.FromResult(s.AnswerQuestion(id, answer))
        | SessionCommand.Approve(id, decision) -> Task.FromResult(s.Approve(id, decision))
        | SessionCommand.Cancel ->
            s.Cancel()
            accepted
        | SessionCommand.CancelRun runId -> Task.FromResult(s.CancelRun runId)
        | SessionCommand.KillProc id ->
            task {
                match! s.KillProcess id with
                | Ok() -> return CommandReply.Accepted
                | Error e -> return CommandReply.Refused e
            }
        | SessionCommand.Rename title -> idle (fun () -> s.Update(Ok { s.Meta with title = title }) |> Task.FromResult)
        | SessionCommand.UpdateSettings [] -> idle (fun () -> accepted)
        | SessionCommand.UpdateSettings settings ->
            idle (fun () ->
                let apply result item =
                    result |> Result.bind (fun m -> setting config m item)

                List.fold apply (Ok s.Meta) settings |> s.Update |> Task.FromResult)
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
                        let next = load fork.id s.Env
                        Task.FromResult(CommandReply.Forked next.Summary)))
        | SessionCommand.Rewind target ->
            idle (fun () ->
                s.Side(
                    ct,
                    fun _ ->
                        task {
                            let! _ = s.Append(Event.Rewind target)
                            return CommandReply.Accepted
                        }
                ))
        | SessionCommand.Compact focus ->
            idle (fun () ->
                task {
                    let! result = (start s (ManualCompact focus) None false ct).completion.Task

                    return
                        match result.outcome with
                        | Outcome.Finished _ -> CommandReply.Accepted
                        | Outcome.Failed e
                        | Outcome.NeedsUser e -> CommandReply.Refused e
                        | Outcome.Exhausted -> CommandReply.Refused "Exhausted"
                        | Outcome.Cancelled -> CommandReply.Refused "Cancelled"
                })
        | SessionCommand.Btw text ->
            if not (globalBudgetAllows 0L) then
                refuse "Exhausted"
            else
                s.Side(ct, question s text)

    let deleteTree (s: Session) =
        task {
            use _writer = s.Writer :> IAsyncDisposable
            do! s.Stop()
            let root = s.Meta
            let children = descendants (Journal.listSessions home false |> get) root
            let hidden = s.Writer.StageDelete(home, children)

            try
                let errors = ResizeArray<string>()

                for m in List.append children [ root ] do
                    for tree in Option.toList m.worktree do
                        match! Agents.cleanup home tree hostEnv with
                        | Ok() -> ()
                        | Error reason -> errors.Add reason

                if errors.Count > 0 then
                    raise (IOException(String.concat Environment.NewLine errors))
            finally
                try
                    if Directory.Exists s.Shared then
                        Directory.Delete(s.Shared, true)
                finally
                    Directory.Delete(hidden, true)
        }

    let cleanupTrees metadata (s: Session) =
        task {
            for m in descendants metadata s.Meta do
                for tree in Option.toList m.worktree do
                    let! _ = Agents.cleanupChild home hostEnv m.id ((=) m) tree
                    ()

            for tree in Option.toList s.Meta.worktree do
                let! _ = Agents.cleanup home tree hostEnv
                ()
        }

    // Only reserve an uncontended ID. Commands arriving after this point wait
    // until both the checkout cleanup and writer disposal have finished.
    let evict id (metadata: Lazy<SessionMeta list>) =
        task {
            let candidate =
                Sync.withLock registry (fun () ->
                    match sessions.TryGetValue id with
                    | true, s when
                        not draining
                        && not (deleting.Contains id)
                        && not (admissions.ContainsKey id)
                        && s.IdleFor idleMs
                        ->
                        reserve id true
                        Some s
                    | _ -> None)

            match candidate with
            | None -> ()
            | Some s ->
                try
                    use _writer = s.Writer :> IAsyncDisposable

                    try
                        do! cleanupTrees metadata.Value s
                    // boundary: a failed checkout cleanup must not strand the session lease.
                    with ex ->
                        Diagnostics.Trace.TraceWarning($"Idle cleanup of {id} failed: {ex.Message}")

                    do! s.Stop()
                finally
                    Sync.withLock registry (fun () -> sessions.Remove id |> ignore)
                    release id true
        }

    let timer =
        new PeriodicTimer(TimeSpan.FromMilliseconds(float (Math.Clamp(idleMs / 2L, 10L, 30_000L))))

    let sweep =
        backgroundTask {
            let mutable running = true

            while running do
                let! tick = timer.WaitForNextTickAsync()
                running <- tick

                if tick then
                    let cutoff = tickCount () - idleMs

                    let candidates =
                        Sync.withLock registry (fun () ->
                            [|
                                for KeyValue(id, s) in sessions do
                                    if not draining && s.LastActivity <= cutoff then
                                        yield id
                            |])

                    // Discover descendants once per sweep, outside the registry.
                    let metadata =
                        lazy
                            (if Directory.Exists(Path.Combine(home, "worktrees")) then
                                 Journal.scanSessions home false
                                 |> Result.defaultValue []
                                 |> List.filter (fun m -> m.role = SessionRole.Child)
                             else
                                 [])

                    for id in candidates do
                        try
                            do! evict id metadata
                        // boundary: isolate teardown failures so later sessions still expire.
                        with ex ->
                            Diagnostics.Trace.TraceError($"Idle eviction of {id} failed: {ex.Message}")
        }

    let shutdown =
        lazy
            (task {
                Sync.withLock registry (fun () ->
                    draining <- true
                    finishChanges ())

                timer.Dispose()
                do! sweep
                do! pendingChanges.Task
                let all = Sync.withLock registry (fun () -> Array.ofSeq sessions.Values)

                use _reviewer = reviewer
                use _gate = gate
                use _dispatcher = dispatcher

                let closeWriters () : Task =
                    task {
                        let failures = ResizeArray<exn>()

                        for s in all do
                            try
                                do! (s.Writer :> IAsyncDisposable).DisposeAsync()
                            // boundary: release every session lease before reporting close failures.
                            with ex ->
                                failures.Add ex

                        if failures.Count > 0 then
                            raise (AggregateException failures)
                    }

                use _writers = Sync.onDisposeAsync closeWriters

                for s in all do
                    s.Cancel()

                let! _ = all |> Array.map _.Stop() |> Task.WhenAll
                let metadata = Journal.listSessions home false |> get

                for s in all do
                    do! cleanupTrees metadata s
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

    member _.CreateSession(request: SessionCreate, ct: CancellationToken, ?autoWorktree: bool) =
        task {
            ct.ThrowIfCancellationRequested()

            Sync.withLock registry (fun () ->
                ensure ()
                creating <- creating + 1)

            try
                let cwd = Agents.directory Environment.CurrentDirectory request.cwd |> get

                let template =
                    Agents.findTemplate (Catalog.load home (Some cwd)) request.template
                    |> Result.defaultWith (invalidArg "template")

                let readOnly = request.readOnly || (template |> Option.exists _.readOnly)

                let addDirs =
                    [ for path, ro in request.addDirs -> get (Agents.directory cwd path), ro ]

                let model =
                    request.model
                    |> Option.orElse (template |> Option.bind _.model)
                    |> Option.orElse config.defaultModel
                    |> Option.orElseWith (fun () -> config.models |> List.tryHead |> Option.map _.name)
                    |> Option.defaultValue ""

                let! useWorktree =
                    if request.worktree || (template |> Option.exists _.worktree) then
                        Task.FromResult true
                    elif defaultArg autoWorktree false && not readOnly then
                        Agents.probeGitWorktree cwd hostEnv ct
                    else
                        Task.FromResult false

                let! worktree =
                    task {
                        if useWorktree then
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
                        readOnly = readOnly
                        createdAt = now
                        updatedAt = now
                    }

                let env =
                    Config.filterLaunchEnv request.env
                    |> Map.fold (fun env key value -> Map.add key value env) hostEnv

                let! session = registerNew env m ct
                return session.Summary
            finally
                Sync.withLock registry (fun () ->
                    creating <- creating - 1
                    finishChanges ())
        }

    member _.GetHistory(id, afterSeq, ct) =
        let cold (dir, meta) =
            let entries = Journal.readEntriesOrThrow dir

            let snapshot =
                {
                    meta = meta
                    status = SessionStatus.Idle
                    activeRunId = None
                    pendingApprovals = Map.empty
                    pendingQuestions = Map.empty
                    activeChildren = []
                    activeProcs = []
                    entries = []
                    latestNote = None
                    snapshotSeq = entries |> List.tryLast |> Option.map _.seq |> Option.defaultValue 0L
                }

            projectHistory afterSeq snapshot entries

        readSession id ct cold (fun s -> s.History afterSeq)

    member _.GetRun(id, runId: RunId, ct: CancellationToken) =
        ct.ThrowIfCancellationRequested()

        if not (RunId.isValid runId) then
            invalidArg "runId" "Invalid run ID."

        Sync.withLock registry (fun () ->
            match sessions.TryGetValue id with
            | true, session when session.ActiveRunId = Some runId -> RunState.Running
            | _ ->
                trimResults (tickCount ())

                match completedRuns.IndexOf(struct (id, runId)) with
                | -1 -> RunState.Unknown
                | index ->
                    let struct (_, _, result) = completedRuns.GetAt(index).Value
                    RunState.Completed result)
        |> Task.FromResult

    member _.Subscribe(id, afterSeq, ct) = subscribe id afterSeq false ct

    member internal _.LocalEvents(id, afterSeq, ct) = subscribe id afterSeq true ct

    member internal _.RequestQuestion(request: QuestionRequest, ct: CancellationToken) =
        withSession request.sessionId ct true (fun s -> s.RequestQuestion(request, None, ct))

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
                    |> Option.map (fun (_, control) ->
                        match control.Push guidance with
                        | Delivery.Accepted -> CommandReply.Accepted
                        | Delivery.QueueFull -> CommandReply.Refused "Child steering queue full."
                        | Delivery.Closed -> CommandReply.Refused "Child no longer available.")

                let reply =
                    match command with
                    | SessionCommand.Steer text -> control (ChildCommand.Steer text)
                    | SessionCommand.Cancel -> control ChildCommand.Cancel
                    | SessionCommand.CancelRun _
                    | SessionCommand.NoticeInput _
                    | SessionCommand.UserInput _
                    | SessionCommand.Print _
                    | SessionCommand.AnswerQuestion _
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
                | None when command.IsCancelRun ->
                    match Sync.withLock registry (fun () -> sessions.TryGetValue id) with
                    | true, s -> return! dispatch s command ct
                    | _ -> return CommandReply.Refused "Run not active."
                | None -> return! withSession id ct true (fun s -> dispatch s command ct)
            with
            | :? IOException
            | :? InvalidDataException
            | :? ArgumentException as ex -> return CommandReply.Refused ex.Message
        }

    member _.UploadMedia(id, upload: MediaUpload, ct) =
        (ct: CancellationToken).ThrowIfCancellationRequested()

        if upload.bytes.Length > 8 * 1024 * 1024 then
            invalidArg "upload" "Image too large."

        withSession id ct true (fun s -> Workspace.saveImage s.Files upload.bytes)
        |> Task.FromResult

    member _.GetMedia(id, fileId, ct) =
        withSession id ct true (fun s -> mediaFile s fileId :> Stream)
        |> Task.FromResult

    member _.StartRun(sessionId, prompt, approvalTtl: TimeSpan option, cleanupProcessesOnExit, ct) =
        if
            approvalTtl
            |> Option.exists (fun ttl -> ttl <= TimeSpan.Zero || ttl.TotalMilliseconds >= float UInt32.MaxValue)
        then
            Error "Invalid approval TTL."
        else
            startRun sessionId (Interactive(User, prompt, [])) approvalTtl cleanupProcessesOnExit ct

    member _.RunHeadless(req: HeadlessRequest, ct: CancellationToken) =
        task {
            try
                match startRun req.sessionId (Headless req) None false ct with
                | Error reason -> return Outcome.Failed reason
                | Ok(_, completion) ->
                    let! result = completion
                    return result.outcome
            with
            | :? IOException
            | :? InvalidDataException
            | :? ArgumentException as ex -> return Outcome.Failed ex.Message
        }

    member _.DeleteSession(id, ct: CancellationToken) =
        task {
            ct.ThrowIfCancellationRequested()

            let s =
                withSession id ct false (fun s ->
                    Sync.withLock registry (fun () ->
                        deleting.Add id |> ignore
                        sessions.Remove id |> ignore

                        for i = completedRuns.Count - 1 downto 0 do
                            let struct (sessionId, _) = completedRuns.GetAt(i).Key

                            if sessionId = id then
                                removeResult i)

                    s)

            try
                do! deleteTree s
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
            getHistory = fun id after ct -> engine.GetHistory(id, after, ct)
            getRun = fun id runId ct -> engine.GetRun(id, runId, ct)
            sendCommand = fun id command ct -> engine.SendCommand(id, command, ct)
            uploadMedia = fun id req ct -> engine.UploadMedia(id, req, ct)
            getMedia = fun id file ct -> engine.GetMedia(id, file, ct)
            subscribe = fun id after ct -> engine.LocalEvents(id, after, ct)
        }
