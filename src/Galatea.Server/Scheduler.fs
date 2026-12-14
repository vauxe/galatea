namespace Galatea.Server

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Engine
open Galatea.Engine.JsonPrimitives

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

module internal ScheduleJson =
    let writeEntry w (s: ScheduleEntry) =
        str w "id" s.id
        flag w "enabled" s.enabled
        str w "prompt" s.prompt
        fields w "session" (fun w -> SessionCreate.write w s.session)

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
            session = property "session" e |> SessionCreate.read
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

        UnixFileStatus.atomicWrite file true (fun stream -> stream.Write bytes)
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
        if ttl <= TimeSpan.Zero || ttl.TotalMilliseconds >= float UInt32.MaxValue then
            invalidArg "defaultTtl" $"Expected a positive TTL below {UInt32.MaxValue} milliseconds."

        Config.ensurePrivateDir home

        match UnixFileStatus.readOwned file limit false with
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
                            env = Config.currentLaunchEnv () |> Map.add "LC_ALL" "C"
                            stdin = [||]
                            timeoutMs = 5000
                            maxOutputBytes = 4096
                        }
                        ct

                match head with
                | Ok r when r.exitCode = 0 -> return { s with worktree = true }
                | Ok r ->
                    let message = Text.Encoding.UTF8.GetString(r.stderr).Trim()

                    if
                        r.exitCode = 128
                        && message.StartsWith("fatal: not a git repository (or any ", StringComparison.Ordinal)
                    then
                        return s
                    else
                        return raise (IOException $"Git probe failed (exit {r.exitCode}): {message}")
                | Error reason -> return raise (IOException $"Git probe failed: {reason}")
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

                        match engine.StartRun(id, e.prompt, Some timeout, true, ct) with
                        | Ok(_, completion) ->
                            reply.SetResult(ScheduleReply.Started id)
                            let! _ = completion
                            ()
                        | Error msg -> reply.SetResult(ScheduleReply.Refused msg)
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
