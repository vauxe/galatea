namespace Galatea.Server

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Engine
open Galatea.Engine.JsonPrimitives

module internal PrivateFiles =
    [<DllImport("libc", ExactSpelling = true)>]
    extern uint32 geteuid()

    let read (path: string) limit privateMode =
        if path.Contains '\000' then
            invalidArg "path" "Invalid file name."

        let cwd = if OperatingSystem.IsMacOS() then -2 else -100

        UnixFileStatus.tryOpenAt cwd path path
        |> Option.map (fun handle ->
            use file = handle

            match UnixFileStatus.statusHandle file with
            | Some s when
                s.owner = geteuid ()
                && int s.mode &&& 0xf000 = 0x8000
                && (if privateMode then
                        int s.mode &&& 0o7777 = 0o600
                    else
                        int s.mode &&& 0o022 = 0)
                ->
                ()
            | _ -> raise (UnauthorizedAccessException $"Expected a user-owned regular file at {path}.")

            use stream = new FileStream(file, FileAccess.Read)

            let length = stream.Length

            if length > int64 limit then
                raise (InvalidDataException $"File exceeds {limit} bytes.")

            let data = Array.zeroCreate<byte>(int length)
            stream.ReadExactly data
            data)

    let replace (path: string) (bytes: byte[]) =
        let tmp =
            Path.Combine(Path.GetDirectoryName path |> nonNull, Path.GetRandomFileName())

        use stream =
            new FileStream(
                tmp,
                FileStreamOptions(
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = enum<UnixFileMode> 0o600
                )
            )

        try
            stream.Write bytes
            stream.Flush true
            File.Move(tmp, path, true)
        with _ ->
            File.Delete tmp
            reraise ()

module internal ScheduleJson =
    let autonomy =
        function
        | Autonomy.Ask -> "ask"
        | Autonomy.Auto -> "auto"
        | Autonomy.Full -> "full"

    let parseAutonomy =
        function
        | "auto" -> Autonomy.Auto
        | "ask" -> Autonomy.Ask
        | "full" -> Autonomy.Full
        | _ -> invalid "Invalid autonomy."

    let writeDirs w (dirs: (string * bool) list) =
        objects w "addDirs" dirs (fun w (path, ro) ->
            str w "path" path
            flag w "readOnly" ro)

    let dirs e =
        listOrEmpty "addDirs" (fun d -> getString "path" d, getBool "readOnly" d) e

    let writeSession w (s: SessionCreate) =
        str w "cwd" s.cwd
        str w "title" s.title
        optStr w "template" s.template
        optStr w "model" s.model
        optStr w "autonomy" (Option.map autonomy s.autonomy)
        flag w "worktree" s.worktree
        flag w "readOnly" s.readOnly
        writeDirs w s.addDirs

        if not s.env.IsEmpty then
            fields w "env" (fun w -> Config.filterLaunchEnv s.env |> Map.iter (str w))

    let session e =
        {
            cwd = getString "cwd" e
            title = defaultArg (tryGetString "title" e) ""
            template = tryGetString "template" e
            model = tryGetString "model" e
            autonomy = Option.map parseAutonomy (tryGetString "autonomy" e)
            addDirs = dirs e
            readOnly = defaultArg (tryGetBool "readOnly" e) false
            worktree = defaultArg (tryGetBool "worktree" e) false
            env =
                match tryGetProperty "env" e with
                | None -> Map.empty
                | Some o ->
                    [ for p in o.EnumerateObject() -> p.Name, asString p.Value ]
                    |> Map.ofList
                    |> Config.filterLaunchEnv
        }

    let writeEntry w (s: ScheduleEntry) =
        str w "id" s.id
        flag w "enabled" s.enabled
        str w "prompt" s.prompt
        fields w "session" (fun w -> writeSession w s.session)

        fields w "trigger" (fun w ->
            match s.trigger with
            | ScheduleTrigger.Once t -> w.WriteString("once", t)
            | ScheduleTrigger.Cron expr -> str w "cron" expr)

    let entry e =
        let t = property "trigger" e

        {
            id = getString "id" e
            enabled = getBool "enabled" e
            prompt = getString "prompt" e
            session = property "session" e |> session
            trigger =
                match tryGetString "cron" t, tryGetProperty "once" t with
                | Some expr, None -> ScheduleTrigger.Cron expr
                | None, Some instant -> ScheduleTrigger.Once(instant.GetDateTimeOffset())
                | _ -> invalid "Expected one schedule trigger."
        }

module Cron =
    let private field lo hi (text: string) =
        let bad () =
            invalidArg "expression" $"Invalid cron field '{text}'."

        let integer (s: string) =
            match Int32.TryParse s with
            | true, n when String.forall Char.IsAsciiDigit s -> n
            | _ -> bad ()

        let allowed = Array.zeroCreate<bool>(hi + 1)

        for part in text.Split ',' do
            let basis, step =
                match part.Split '/' with
                | [| basis |] -> basis, None
                | [| basis; n |] -> basis, Some(integer n)
                | _ -> bad ()

            let a, b =
                match basis.Split '-' with
                | [| "*" |] -> lo, hi
                | [| first; last |] -> integer first, integer last
                | [| n |] ->
                    let first = integer n
                    first, if step.IsSome then hi else first
                | _ -> bad ()

            let stride = defaultArg step 1

            if a < lo || b > hi || a > b || stride < 1 then
                bad ()

            for n in a .. min stride (hi + 1) .. b do
                allowed[n] <- true

        allowed

    let next (expression: string) (after: DateTimeOffset) : Result<DateTimeOffset, string> =
        try
            match expression.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) with
            | [| mi; hr; dom; mo; dow |] when expression.Length <= 256 ->
                let minutes, hours, days, months, week =
                    field 0 59 mi, field 0 23 hr, field 1 31 dom, field 1 12 mo, field 0 7 dow

                week[0] <- week[0] || week[7]
                let mutable date = after.UtcDateTime.Date
                let mutable found = None
                // Eight years covers leap days across a non-leap century.
                let last = date.AddYears 8

                while found.IsNone && date <= last do
                    let d, w = days[date.Day], week[int date.DayOfWeek]
                    let matches = if dom = "*" || dow = "*" then d && w else d || w

                    if months[date.Month] && matches then
                        let mutable m =
                            if date = after.UtcDateTime.Date then
                                after.UtcDateTime.Hour * 60 + after.UtcDateTime.Minute + 1
                            else
                                0

                        while m < 1440 && found.IsNone do
                            if hours[m / 60] && minutes[m % 60] then
                                found <- Some(DateTimeOffset(date.AddMinutes(float m)))

                            m <- m + 1

                    date <- date.AddDays 1.

                found |> Option.map Ok |> Option.defaultValue (Error "Impossible cron date.")
            | _ -> Error "Expected five cron fields."
        with :? ArgumentException as e ->
            Error e.Message

    let internal nextAndTtl expression scheduled now (ttl: TimeSpan) =
        let following t =
            next expression t |> Result.defaultWith invalidOp

        let due = following now

        let interval =
            match scheduled with
            | Some fired -> due - fired
            | None -> following due - due

        due, min ttl (interval / 2.)

[<Sealed; NoEquality; NoComparison>]
type Scheduler(home: string, engine: SessionEngine, ?defaultTtl: TimeSpan) =
    let ttl = defaultArg defaultTtl (TimeSpan.FromMinutes 15.)
    let file = Path.Combine(Path.GetFullPath home, "schedules.json")
    let limit = 1048576
    let gate = Lock()
    let running = Dictionary<string, Task>()
    let stop = new CancellationTokenSource()
    let ct = stop.Token
    let ensureActive () = ct.ThrowIfCancellationRequested()
    let mutable draining = false
    let mutable ticker: Task option = None
    let mutable entries: Map<string, ScheduleEntry * DateTimeOffset option> = Map.empty

    let items (values: Map<_, _>) =
        [ for KeyValue(_, (e, _)) in values -> e ]

    let save next =
        let bytes =
            writeBytes (fun w -> objects w "entries" (items next) ScheduleJson.writeEntry)

        if bytes.Length > limit then
            raise (InvalidDataException "Schedule file exceeds 1 MiB.")

        PrivateFiles.replace file bytes
        entries <- next

    let prepare now (e: ScheduleEntry) =
        if
            String.IsNullOrWhiteSpace e.id
            || e.id = "."
            || e.id = ".."
            || e.id.IndexOfAny([| '/'; '\\'; '\000' |]) >= 0
        then
            Error "Invalid schedule ID."
        else
            match e.trigger with
            | ScheduleTrigger.Once t -> Ok t
            | ScheduleTrigger.Cron expr -> Cron.next expr now
            |> Result.map (fun t ->
                let enabled = e.enabled && t > now

                { e with
                    enabled = enabled
                    session =
                        { e.session with
                            env = Config.filterLaunchEnv e.session.env
                        }
                },
                if enabled then Some t else None)

    do
        if ttl <= TimeSpan.Zero then
            invalidArg "defaultTtl" "Expected a positive TTL."

        Config.ensurePrivateDir home

        match PrivateFiles.read file limit false with
        | None -> ()
        | Some bytes ->
            let require r =
                Result.defaultWith (InvalidDataException >> raise) r

            let stored =
                parseObject (ReadOnlyMemory bytes) (getList "entries" ScheduleJson.entry)
                |> require

            let now = DateTimeOffset.UtcNow

            for e in stored do
                if entries.ContainsKey e.id then
                    raise (InvalidDataException "Duplicate schedule ID.")

                entries <- entries.Add(e.id, prepare now e |> require)

            if stored |> List.exists (fun e -> e.enabled <> (fst entries[e.id]).enabled) then
                save entries

    let worktree (s: SessionCreate) =
        task {
            let readOnlyTemplate name =
                let cwd =
                    HostPaths.resolveRealPath s.cwd |> Result.defaultWith (IOException >> raise)

                Catalog.load home (Some cwd)
                |> List.exists (fun t -> t.kind = CatalogKind.Agent && t.name = name && t.readOnly)

            if s.readOnly || s.worktree || Option.exists readOnlyTemplate s.template then
                return s
            else
                let! head =
                    Process.runDirect
                        {
                            command = "git"
                            args =
                                [
                                    "--no-pager"
                                    "-c"
                                    "core.hooksPath=/dev/null"
                                    "-c"
                                    "core.fsmonitor=false"
                                    "-c"
                                    "core.sshCommand=false"
                                    "rev-parse"
                                    "--verify"
                                    "HEAD^{commit}"
                                ]
                            cwd = Path.GetFullPath s.cwd
                            env = Config.currentLaunchEnv ()
                            stdin = [||]
                            timeoutMs = 5000
                            maxOutputBytes = 4096
                        }
                        ct

                return
                    { s with
                        worktree = Result.exists (fun r -> r.exitCode = 0) head
                    }
        }

    // Follow the live queue, retaining individual deadlines across a slow-subscriber reconnect.
    let monitor id (timeout: TimeSpan) =
        task {
            let mutable deadlines = Map.empty<string, int64>
            let mutable active = true

            let track key =
                if not (deadlines.ContainsKey key) then
                    deadlines <- deadlines.Add(key, Environment.TickCount64 + int64 timeout.TotalMilliseconds)

            while active do
                use events = engine.Subscribe(id, Int64.MaxValue, ct).GetAsyncEnumerator ct
                let mutable reading = true

                while reading && active do
                    let next = events.MoveNextAsync().AsTask()

                    // A continuous stream of deltas must not starve expiry.
                    while not deadlines.IsEmpty
                          && (not next.IsCompleted || Seq.min deadlines.Values <= Environment.TickCount64) do
                        let due = Seq.min deadlines.Values

                        try
                            let! _ =
                                next.WaitAsync(
                                    TimeSpan.FromMilliseconds(
                                        float (Math.Clamp(due - Environment.TickCount64, 0L, 86400000L))
                                    ),
                                    ct
                                )

                            ()
                        with :? TimeoutException ->
                            ()

                        for KeyValue(key, deadline) in deadlines do
                            if deadline <= Environment.TickCount64 then
                                deadlines <- deadlines.Remove key

                                let! _ =
                                    engine.SendCommand(
                                        id,
                                        SessionCommand.Approve(key, Deny(Some "Unattended approval TTL expired.")),
                                        ct
                                    )

                                ()

                    let! more = next
                    reading <- more

                    if more then
                        match events.Current with
                        | ServerEvent.Snapshot h ->
                            active <- h.status <> SessionStatus.Idle
                            deadlines <- deadlines |> Map.filter (fun k _ -> h.pendingApprovals.ContainsKey k)

                            for key in h.pendingApprovals.Keys do
                                track key
                        | ServerEvent.ApprovalRequired a -> track a.approvalId
                        | ServerEvent.ApprovalResolved key -> deadlines <- deadlines.Remove key
                        | ServerEvent.StatusChanged s -> active <- s <> SessionStatus.Idle
                        | ServerEvent.Completed _ -> active <- false
                        | ServerEvent.Delta _
                        | ServerEvent.ToolEvent _
                        | ServerEvent.BoardPosted _
                        | ServerEvent.EntryCommitted _
                        | ServerEvent.Error _ -> ()
        }

    let launch (e: ScheduleEntry) timeout =
        let reply =
            TaskCompletionSource<ScheduleReply>(TaskCreationOptions.RunContinuationsAsynchronously)

        let job =
            task {
                do! Task.Yield()

                try
                    try
                        let! request = worktree e.session
                        let! s = engine.CreateSession(request, ct)
                        let id = s.meta.id
                        let! result = engine.SendCommand(id, SessionCommand.UserInput(e.prompt, []), ct)

                        match result with
                        | CommandReply.Accepted ->
                            reply.SetResult(ScheduleReply.Started id)
                            do! monitor id timeout
                        | CommandReply.Refused msg -> reply.SetResult(ScheduleReply.Refused msg)
                        | CommandReply.BoardPosted _
                        | CommandReply.Forked _
                        | CommandReply.Answer _ -> invalidOp "Unexpected input reply."
                    with
                    | :? OperationCanceledException when ct.IsCancellationRequested -> reply.TrySetCanceled ct |> ignore
                    // boundary: isolate unattended jobs and report launch errors to manual callers.
                    | ex ->
                        if not (reply.TrySetResult(ScheduleReply.Refused ex.Message)) then
                            Console.Error.WriteLine($"Schedule {e.id} stopped: {ex.Message}")
                finally
                    Sync.withLock gate (fun () -> running.Remove e.id |> ignore)
            }

        running.Add(e.id, job)
        reply.Task

    let refuse reason =
        Task.FromResult(ScheduleReply.Refused reason)

    let disarm (e: ScheduleEntry) =
        save (entries.Add(e.id, ({ e with enabled = false }, None)))

    let trigger (e: ScheduleEntry) scheduled now =
        let timeout =
            match e.trigger with
            | ScheduleTrigger.Once _ ->
                disarm e
                ttl
            | ScheduleTrigger.Cron expr ->
                let due, timeout = Cron.nextAndTtl expr scheduled now ttl

                if scheduled.IsSome then
                    entries <- entries.Add(e.id, (e, Some due))

                timeout

        launch e timeout

    // Reschedule relative to the wake-up time, never walking the missed minutes.
    let tickEntry now (e: ScheduleEntry) due =
        let minute = TimeSpan.FromMinutes 1.

        match e.trigger with
        | ScheduleTrigger.Cron expr when now - due >= minute || running.ContainsKey e.id ->
            let next = Cron.next expr now |> Result.defaultWith invalidOp
            entries <- entries.Add(e.id, (e, Some next))
        | ScheduleTrigger.Once _ when now - due > minute -> disarm e
        | ScheduleTrigger.Once _ when running.ContainsKey e.id -> ()
        | ScheduleTrigger.Once _
        | ScheduleTrigger.Cron _ -> trigger e (Some due) now |> ignore

    let tick now =
        ensureActive ()

        if not draining then
            for KeyValue(_, (e, due)) in entries do
                match due with
                | Some t when t <= now ->
                    try
                        tickEntry now e t
                    // boundary: a failed disarm or launch must not starve other due entries.
                    with ex ->
                        Console.Error.WriteLine($"Schedule {e.id}: {ex.Message}")
                | Some _
                | None -> ()

    let runTimer tickAt =
        task {
            use timer = new PeriodicTimer(TimeSpan.FromMilliseconds 250.)

            try
                while not ct.IsCancellationRequested do
                    let! _ = timer.WaitForNextTickAsync ct

                    try
                        tickAt DateTimeOffset.UtcNow
                    // boundary: keep processing future ticks after an unexpected tick failure.
                    with ex when not ct.IsCancellationRequested ->
                        Console.Error.WriteLine(ex.Message)
            with :? OperationCanceledException when ct.IsCancellationRequested ->
                ()
        }

    let dispose =
        lazy
            (task {
                let work =
                    Sync.withLock gate (fun () ->
                        stop.Cancel()
                        Array.append (Option.toArray ticker) (Array.ofSeq running.Values))

                try
                    do! Task.WhenAll work
                finally
                    stop.Dispose()
            })

    member _.TryBeginIdleDrain() =
        Sync.withLock gate (fun () ->
            if running.Count > 0 || not (engine.TryBeginIdleDrain()) then
                false
            else
                draining <- true
                true)

    member _.Manage(op, ct: CancellationToken) =
        ct.ThrowIfCancellationRequested()

        Sync.withLock gate (fun () ->
            ensureActive ()

            let list () =
                items entries |> ScheduleReply.Entries |> Task.FromResult

            match op with
            | ScheduleOp.List -> list ()
            | ScheduleOp.Add _
            | ScheduleOp.Remove _
            | ScheduleOp.Run _ when draining -> refuse "Scheduler is draining."
            | ScheduleOp.Remove id ->
                if not (entries.ContainsKey id) then
                    refuse "Unknown schedule."
                else
                    save (entries.Remove id)
                    list ()
            | ScheduleOp.Add e ->
                match prepare DateTimeOffset.UtcNow e with
                | Error reason -> refuse reason
                | Ok item ->
                    save (entries.Add(e.id, item))
                    list ()
            | ScheduleOp.Run id ->
                match entries.TryFind id with
                | Some(e, Some _) when not (running.ContainsKey id) -> trigger e None DateTimeOffset.UtcNow
                | Some _ -> refuse "Schedule disabled or already running."
                | None -> refuse "Unknown schedule.")
        |> fun reply -> reply.WaitAsync ct

    member internal _.Tick(now) = Sync.withLock gate (fun () -> tick now)

    member this.Start() =
        Sync.withLock gate (fun () ->
            ensureActive ()

            if ticker.IsNone then
                ticker <- Some(runTimer this.Tick))

    member _.DisposeAsync() = ValueTask(dispose.Value)

    interface IAsyncDisposable with
        member this.DisposeAsync() = this.DisposeAsync()
