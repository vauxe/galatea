module Galatea.Tests.SchedulerTests

open System
open System.IO
open System.Net
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea
open Galatea.Engine
open Galatea.Server
open Galatea.Tests.EngineFixture
open Galatea.Tests.ProviderFixture
open Galatea.Tests.ServerTests

let private cron =
    testList
        "unit.scheduler"
        [
            test "strictly next UTC tick with lists, steps, ranges, weekdays and month boundaries" {
                let at day hour minute =
                    DateTimeOffset(2026, 12, day, hour, minute, 0, TimeSpan.Zero)

                let next expr t = Cron.next expr t |> ok
                Expect.equal (next "*/15 8-10 * 11,12 1-5" (at 11 10 45)) (at 14 8 0) "Friday to Monday"
                Expect.equal (next "0-30/5 * * * *" (at 1 7 26)) (at 1 7 30) "inclusive end"
                Expect.equal (next "0-30/5 * * * *" (at 1 7 30)) (at 1 8 0) "bounded range"
                Expect.equal (next "9-17/2 * * * 1-5" (at 11 7 9)) (at 11 7 11) "stepped weekdays"
                Expect.equal (next "5/15 * * * *" (at 1 7 35)) (at 1 7 50) "stepped start"
                Expect.equal (next "5/1 * * * *" (at 1 7 5)) (at 1 7 6) "explicit step of one"
                Expect.equal (next "1,31 * * * *" (at 1 7 1)) (at 1 7 31) "strict"
                Expect.equal (next "0 0 * * 7" (at 12 11 2)) (at 13 0 0) "Sunday alias"
                Expect.equal (next "0 0 20 * 0" (at 12 11 2)) (at 13 0 0) "either restricted day"

                Expect.equal
                    (next "0 0 29 2 *" (at 31 0 0))
                    (DateTimeOffset(2028, 2, 29, 0, 0, 0, TimeSpan.Zero))
                    "leap day"

                Expect.equal
                    (next "* * * * *" ((at 31 23 59).AddSeconds 57.))
                    (DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero))
                    "year"
            }
            test "unattended approval TTL is capped at half the interval for timed and manual runs" {
                let fired = DateTimeOffset(2026, 12, 1, 7, 0, 0, TimeSpan.Zero)
                let now = fired.AddSeconds 45.
                let ttl = TimeSpan.FromMinutes 15.

                for scheduled in [ Some fired; None ] do
                    let due, cap = Cron.nextAndTtl "* * * * *" scheduled now ttl
                    Expect.equal (due, cap) (fired.AddMinutes 1., TimeSpan.FromSeconds 30.) "whole interval"
                    Expect.equal (Cron.nextAndTtl "0 * * * *" scheduled now ttl |> snd) ttl "shorter default wins"
            }
            test "reject malformed and impossible timers" {
                for expr in
                    [
                        "* * *"
                        "*/0 * * * *"
                        "1-5/0 * * * *"
                        "1/2/3 * * * *"
                        "61/1 * * * *"
                        "60 * * * *"
                        "0 -1 * * *"
                        "* * 0 * *"
                        "* * * 13 *"
                        "* * * * 8"
                        "* * 31 2 *"
                        "1, * * * *"
                        "5-1 * * * *"
                    ] do
                    Expect.isError (Cron.next expr DateTimeOffset.UtcNow) expr
            }
        ]

let private entry tmp trigger =
    {
        id = "daily"
        enabled = true
        trigger = trigger
        session = create ((tmp: TempDir).Dir "repo")
        prompt = "run this"
    }

let private future = ScheduleTrigger.Cron "0 0 1 1 *"

let private started =
    function
    | ScheduleReply.Started id -> id
    | ScheduleReply.Refused msg -> failtest msg
    | ScheduleReply.Entries _ -> failtest "expected run"

let private add (scheduler: Scheduler) e =
    task {
        let! reply = scheduler.Manage(ScheduleOp.Add e, ct)
        Expect.equal reply (ScheduleReply.Entries [ e ]) "stored"
    }

let private fixture name run =
    testCaseTask name
    <| fun () ->
        task {
            use tmp = new TempDir()
            let listener, url = LoopbackHttp.listenHttp ()
            use provider = listener
            let home = tmp.Dir "home"
            use engine = new SessionEngine(home, config url)
            let work: Task<unit> = run tmp home engine provider
            do! work.WaitAsync(TimeSpan.FromSeconds 20.)
        }

let private timers =
    testList
        "integration.scheduler"
        [
            fixture "reject an oversized default approval TTL at construction"
            <| fun _ home engine _ ->
                task {
                    for ttl in [ TimeSpan.FromMilliseconds(float UInt32.MaxValue); TimeSpan.FromDays 60. ] do
                        try
                            use _scheduler = new Scheduler(home, engine, defaultTtl = ttl)
                            failtest "accepted an oversized TTL"
                        with :? ArgumentException as ex ->
                            Expect.equal ex.ParamName "defaultTtl" "constructor parameter"
                }
            testCaseTask "reject links, writable-by-others files, oversized and malformed stores"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    use engine = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                    let file = tmp.Path "home/schedules.json"
                    let target = tmp.Write "other" """{"entries":[]}"""
                    let load () = new Scheduler(home, engine) |> ignore
                    File.CreateSymbolicLink(file, target) |> ignore
                    Expect.throwsT<IOException> load "O_NOFOLLOW"
                    File.Delete file
                    File.Copy(target, file)
                    File.SetUnixFileMode(file, enum<UnixFileMode> 0o666)
                    Expect.throwsT<UnauthorizedAccessException> load "no foreign writes"
                    File.SetUnixFileMode(file, enum<UnixFileMode> 0o600)
                    File.WriteAllText(file, "invalid")
                    Expect.throwsT<InvalidDataException> load "corrupt store"
                    File.WriteAllBytes(file, Array.zeroCreate (1048576 + 1))
                    Expect.throwsT<InvalidDataException> load "bounded read"
                }
            fixture "one-shot persistence precedes launch, survives restart and cannot be re-fired"
            <| fun tmp home engine listener ->
                task {
                    use scheduler = new Scheduler(home, engine)
                    let e = entry tmp (ScheduleTrigger.Once(DateTimeOffset.UtcNow.AddMilliseconds 500.))
                    do! add scheduler e
                    scheduler.Start()
                    scheduler.Start()
                    let! request = accept listener
                    let! _ = readBody request
                    let file = tmp.Path "home/schedules.json"
                    Expect.equal (mode file) 0o600 "private"

                    let stored =
                        File.ReadAllBytes file
                        |> Api.decode (Galatea.Engine.JsonPrimitives.getList "entries" ScheduleJson.entry)

                    Expect.equal stored [ { e with enabled = false } ] "already disarmed"
                    reply request 200 "text/event-stream" (answer "done")
                    do! scheduler.DisposeAsync()
                    use restarted = new Scheduler(home, engine)
                    restarted.Start()
                    let! attempted = restarted.Manage(ScheduleOp.Run e.id, ct)
                    Expect.isTrue attempted.IsRefused "disabled on disk"
                    do! Task.Delay 350
                    let! sessions = engine.ListSessions ct
                    Expect.equal sessions.Length 1 "no double fire"
                }
            fixture "missed one-shot skipped on restart, no historical cron catch-up"
            <| fun tmp home engine _ ->
                task {
                    let missed = entry tmp (ScheduleTrigger.Once(DateTimeOffset.UtcNow.AddMinutes -2.))

                    let repeat =
                        { entry tmp (ScheduleTrigger.Cron "* * * * *") with
                            id = "repeat"
                        }

                    let file = tmp.Path "home/schedules.json"

                    let data =
                        Galatea.Engine.JsonPrimitives.writeBytes (fun w ->
                            Galatea.Engine.JsonPrimitives.objects
                                w
                                "entries"
                                [ missed; repeat ]
                                ScheduleJson.writeEntry)

                    UnixFileStatus.atomicWrite file true (fun stream -> stream.Write data)

                    use scheduler = new Scheduler(home, engine)
                    scheduler.Start()
                    let! reply = scheduler.Manage(ScheduleOp.List, ct)

                    Expect.equal
                        reply
                        (ScheduleReply.Entries [ { missed with enabled = false }; repeat ])
                        "missed once expired"

                    let! sessions = engine.ListSessions ct
                    Expect.isEmpty sessions "no backfill"
                }
            fixture "sleep skips missed ticks and the next live minute fires once"
            <| fun tmp home engine listener ->
                task {
                    use scheduler = new Scheduler(home, engine)
                    let e = entry tmp (ScheduleTrigger.Cron "* * * * *")
                    do! add scheduler e
                    let wake = DateTimeOffset.UtcNow.AddHours 6.

                    let once =
                        { entry tmp (ScheduleTrigger.Once(wake.AddSeconds -61.)) with
                            id = "old"
                        }

                    let! _ = scheduler.Manage(ScheduleOp.Add once, ct)
                    scheduler.Tick wake
                    let! list = scheduler.Manage(ScheduleOp.List, ct)

                    Expect.equal
                        list
                        (ScheduleReply.Entries [ e; { once with enabled = false } ])
                        "missed timer expired"

                    let now = (Cron.next "* * * * *" wake |> ok).AddSeconds 59.
                    scheduler.Tick now
                    scheduler.Tick now
                    let! _ = exchange listener (answer "now")
                    let! all = engine.ListSessions ct
                    let current = List.exactlyOne all
                    let! _ = idle (InProcessEngineClient.create engine) current.meta.id
                    let! sessions = engine.ListSessions ct
                    Expect.equal sessions.Length 1 "only one live tick"
                }
            fixture "a failed disarm cannot starve a due cron and a one-shot can retry within one minute"
            <| fun tmp home engine listener ->
                task {
                    use scheduler = new Scheduler(home, engine)
                    let due = Cron.next "* * * * *" (DateTimeOffset.UtcNow.AddHours 1.) |> ok
                    let once = entry tmp (ScheduleTrigger.Once(due.AddSeconds -55.))

                    let cron =
                        { entry tmp (ScheduleTrigger.Cron "* * * * *") with
                            id = "later"
                        }

                    do! add scheduler once
                    let! _ = scheduler.Manage(ScheduleOp.Add cron, ct)
                    scheduler.Tick(due.AddMinutes -1.)
                    let file = tmp.Path "home/schedules.json"
                    File.Delete file
                    Directory.CreateDirectory file |> ignore
                    scheduler.Tick(due.AddSeconds 1.)
                    let! _ = exchange listener (answer "cron")
                    let! listed = scheduler.Manage(ScheduleOp.List, ct)
                    Expect.equal listed (ScheduleReply.Entries [ once; cron ]) "failed disarm retained"
                    Directory.Delete file
                    scheduler.Tick(due.AddSeconds 5.)
                    let! _ = exchange listener (answer "once")
                    let! sessions = engine.ListSessions ct
                    Expect.equal sessions.Length 2 "one-shot still due at 60s"
                    let! after = scheduler.Manage(ScheduleOp.List, ct)

                    Expect.equal
                        after
                        (ScheduleReply.Entries [ { once with enabled = false }; cron ])
                        "disarmed on retry"
                }
            fixture "idle drain cannot cross a launch or disarm a pending one-shot"
            <| fun tmp home engine listener ->
                task {
                    use scheduler = new Scheduler(home, engine)
                    let due = DateTimeOffset.UtcNow.AddHours 1.
                    let once = entry tmp (ScheduleTrigger.Once due)
                    do! add scheduler once

                    // Hold the launch continuation at Task.Yield until the competing drain has run.
                    let! pending, active, drained =
                        Task.Factory.StartNew(
                            (fun () ->
                                let run = scheduler.Manage(ScheduleOp.Run once.id, ct)
                                run, engine.ActiveSessionCount(), scheduler.TryBeginIdleDrain()),
                            ct,
                            TaskCreationOptions.None,
                            ConcurrentExclusiveSchedulerPair().ExclusiveScheduler
                        )

                    Expect.equal (active, drained) (0, false) "reserved before engine admission"
                    let! first = pending
                    do! add scheduler once
                    let file = tmp.Path "home/schedules.json"
                    let armed = File.ReadAllBytes file
                    scheduler.Tick due
                    Expect.sequenceEqual (File.ReadAllBytes file) armed "re-armed timer waits for previous launch"
                    let! _ = exchange listener (answer "once")
                    let! _ = idle (InProcessEngineClient.create engine) (started first)
                    do! TestSupport.waitUntil limit (fun _ -> Task.FromResult(scheduler.TryBeginIdleDrain())) "drain"
                    scheduler.Tick due
                    let! refused = scheduler.Manage(ScheduleOp.Run once.id, ct)
                    Expect.isTrue refused.IsRefused "manual launch blocked"
                    Expect.sequenceEqual (File.ReadAllBytes file) armed "neither trigger disarmed the timer"
                    do! scheduler.DisposeAsync()

                    Expect.throwsT<OperationCanceledException>
                        (fun () -> scheduler.Manage(ScheduleOp.List, ct) |> ignore)
                        "late call"
                }
            fixture "HTTP idle upgrade conflicts with a scheduled run and immediately restarts with pending timers"
            <| fun tmp home engine listener ->
                task {
                    use! _host = Host.StartAsync(home, engine, binaryHash = "old")
                    use client = Client.connectUnix home
                    let cron = entry tmp future

                    let once =
                        { entry tmp (ScheduleTrigger.Once(DateTimeOffset.UtcNow.AddHours 1.)) with
                            id = "next"
                        }

                    let! _ = client.manageSchedules (ScheduleOp.Add cron) ct
                    let! _ = client.manageSchedules (ScheduleOp.Add once) ct
                    let! run = client.manageSchedules (ScheduleOp.Run cron.id) ct
                    let! request = accept listener
                    let! _ = readBody request

                    let upgrade token =
                        Client.tryIdleUpgradeRestart home "new" token

                    let! busy = upgrade ct
                    Expect.isFalse busy "409 Conflict"
                    let! health = Client.getHealth home ct
                    Expect.isFalse health.draining "admission still open"
                    reply request 200 "text/event-stream" (answer "done")
                    let! _ = idle client.engine (started run)
                    do! TestSupport.waitUntil limit upgrade "200 OK on idle"
                    use replacement = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                    use! _restart = Host.StartAsync(home, replacement, binaryHash = "new")
                    use next = Client.connectUnix home
                    let! listed = next.manageSchedules ScheduleOp.List ct
                    Expect.equal listed (ScheduleReply.Entries [ cron; once ]) "pending timer preserved"
                }
            fixture "failed one-shot disarm prevents admission"
            <| fun tmp home engine _ ->
                task {
                    use scheduler = new Scheduler(home, engine)
                    let e = entry tmp (ScheduleTrigger.Once(DateTimeOffset.UtcNow.AddHours 1.))
                    do! add scheduler e
                    File.Delete(tmp.Path "home/schedules.json")
                    tmp.Dir "home/schedules.json" |> ignore

                    let run () =
                        task {
                            let! _ = scheduler.Manage(ScheduleOp.Run e.id, ct)
                            ()
                        }

                    do! TestSupport.throwsTask<IOException> run "must persist first"
                    let! sessions = engine.ListSessions ct
                    Expect.isEmpty sessions "no launch"
                }
            fixture "concurrent triggers are single-flight through approval and TTL deny"
            <| fun tmp home engine listener ->
                task {
                    use scheduler =
                        new Scheduler(home, engine, defaultTtl = TimeSpan.FromMilliseconds 300.)

                    let e = entry tmp future
                    do! add scheduler e

                    let run () =
                        scheduler.Manage(ScheduleOp.Run e.id, ct)

                    let! replies = Task.WhenAll(Array.init 8 (fun _ -> run ()))

                    let id =
                        Array.filter (fun (r: ScheduleReply) -> r.IsStarted) replies
                        |> Array.exactlyOne
                        |> started

                    Expect.equal (Array.filter (fun (r: ScheduleReply) -> r.IsRefused) replies).Length 7 "single winner"
                    let! current = engine.GetHistory(id, 0L, ct)
                    let runId = current.activeRunId.Value
                    let! _ = exchange listener (calls [ shell ])
                    let! overlap = run ()
                    Expect.isTrue overlap.IsRefused "still active"
                    let! body = exchange listener (answer "settled")
                    Expect.stringContains body "Unattended approval TTL expired." "explicit denial"
                    let! h = idle (InProcessEngineClient.create engine) id
                    Expect.isEmpty h.pendingApprovals "resolved"
                    Expect.isNone h.activeRunId "scheduled run has settled"
                    let! result = engine.GetRun(id, runId, ct)
                    Expect.isTrue result.IsCompleted "scheduled run retained"
                    let! sessions = engine.ListSessions ct
                    Expect.equal sessions.Length 1 "one admission"
                }
            fixture "a failed git probe refuses a writable schedule before session creation"
            <| fun tmp home engine _ ->
                task {
                    use scheduler = new Scheduler(home, engine)
                    let e = entry tmp future
                    GitFixture.run e.session.cwd [ "init"; "-q" ]
                    do! add scheduler e
                    let! reply = scheduler.Manage(ScheduleOp.Run e.id, ct)

                    match reply with
                    | ScheduleReply.Refused reason -> Expect.stringContains reason "Git probe failed" "unborn HEAD"
                    | ScheduleReply.Started _
                    | ScheduleReply.Entries _ -> failtest "ran in the unverified checkout"

                    let! sessions = engine.ListSessions ct
                    Expect.isEmpty sessions "no fallback in the original directory"
                }

            fixture "scheduled completion and idle drain wait for background process cleanup"
            <| fun tmp home engine listener ->
                task {
                    use scheduler = new Scheduler(home, engine)
                    let job = entry tmp future

                    let e =
                        { job with
                            session =
                                { job.session with
                                    autonomy = Some Autonomy.Full
                                }
                        }

                    do! add scheduler e

                    let run () =
                        scheduler.Manage(ScheduleOp.Run e.id, ct)

                    let! reply = run ()
                    let id = started reply

                    let! _ =
                        exchange
                            listener
                            (calls
                                [
                                    "shell",
                                    """{"op":"exec","cmd":"trap '' TERM; echo $$ > pid; exec sleep 30","background":true}"""
                                ])

                    let! pending = accept listener
                    let! _ = readBody pending
                    let pidFile = tmp.Path "repo/pid"

                    do!
                        TestSupport.waitUntil
                            limit
                            (fun _ -> Task.FromResult(File.Exists pidFile && File.ReadAllText(pidFile).Trim() <> ""))
                            "process started"

                    let pid = int (File.ReadAllText pidFile)
                    let! live = engine.GetHistory(id, 0L, ct)
                    Expect.equal live.activeProcs.Length 1 "visible while running"
                    let! overlap = run ()
                    Expect.isTrue overlap.IsRefused "single-flight"
                    ProviderFixture.reply pending 200 "text/event-stream" (answer "done")
                    let! settled = idle (InProcessEngineClient.create engine) id
                    Expect.isEmpty settled.activeProcs "no live handle"

                    Expect.throwsT<ArgumentException>
                        (fun () -> Diagnostics.Process.GetProcessById pid |> ignore)
                        "reaped before idle"

                    do!
                        TestSupport.waitUntil
                            limit
                            (fun _ -> Task.FromResult(scheduler.TryBeginIdleDrain()))
                            "reservation released"
                }

            testSequenced
            <| testCaseTask "a template change during the Git probe cannot split the launch decision" (fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "state"
                    let job = entry tmp future
                    do! AgentsTests.initRepo job.session.cwd
                    tmp.Write "state/agents/job.md" "---\nmodel: before\n---\nOriginal" |> ignore

                    tmp.Write "replacement" "---\nmodel: after\nreadonly: true\n---\nReplacement"
                    |> ignore

                    let git =
                        tmp.Write
                            "bin/git"
                            """#!/bin/sh
PATH=${PATH#*:}
case " $* " in
  *" rev-parse "*) if [ -f ../replacement ]; then mv ../replacement ../state/agents/job.md; fi ;;
esac
exec git "$@"
"""

                    File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)
                    let original = Environment.GetEnvironmentVariable "PATH"

                    try
                        Environment.SetEnvironmentVariable("PATH", tmp.Path "bin" + ":" + original)
                        use engine = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                        use scheduler = new Scheduler(home, engine)

                        let session =
                            { job.session with
                                template = Some "job"
                                model = None
                            }

                        do! add scheduler { job with session = session }
                        let! reply = scheduler.Manage(ScheduleOp.Run job.id, ct)
                        let! snapshot = engine.GetHistory(started reply, 0L, ct)
                        Expect.isFalse (File.Exists(tmp.Path "replacement")) "probe changed the template"
                        Expect.equal snapshot.meta.model "before" "original model"
                        Expect.isFalse snapshot.meta.readOnly "original permissions"
                        Expect.isSome snapshot.meta.worktree "writable schedule isolated"
                    finally
                        Environment.SetEnvironmentVariable("PATH", original)
                })

            fixture "writable git sessions run in worktrees, read-only sessions stay in place"
            <| fun tmp home engine listener ->
                task {
                    use scheduler = new Scheduler(home, engine)
                    let baseEntry = entry tmp future
                    do! AgentsTests.initRepo baseEntry.session.cwd

                    tmp.Write "home/agents/review.md" "---\nreadonly: true\n---\nReview only."
                    |> ignore

                    for ro, template in [ false, None; true, None; false, Some "review" ] do
                        let e =
                            { baseEntry with
                                id = defaultArg template (string ro)
                                session =
                                    { baseEntry.session with
                                        readOnly = ro
                                        template = template
                                    }
                            }

                        do! add scheduler e
                        let! reply = scheduler.Manage(ScheduleOp.Run e.id, ct)
                        let id = started reply
                        let! _ = exchange listener (answer "done")
                        let! _ = idle (InProcessEngineClient.create engine) id
                        let! sessions = engine.ListSessions ct
                        let meta = (List.exactlyOne sessions).meta
                        let readOnly = ro || template.IsSome
                        Expect.equal meta.readOnly readOnly "resolved template"
                        Expect.equal meta.worktree.IsSome (not readOnly) "default isolation"
                        Expect.equal (meta.cwd = baseEntry.session.cwd) readOnly "checkout"
                        do! engine.DeleteSession(id, ct)
                        let! _ = scheduler.Manage(ScheduleOp.Remove e.id, ct)
                        ()
                }
            fixture "HTTP schedule add, update, list, trigger, overlap, removal and unknown id"
            <| fun tmp home engine listener ->
                task {
                    use! _host = Host.StartAsync(home, engine)
                    use client = Client.connectUnix home
                    let manage op = client.manageSchedules op ct
                    let e = entry tmp future

                    let! bad =
                        manage (
                            ScheduleOp.Add
                                { e with
                                    trigger = ScheduleTrigger.Cron "broken"
                                }
                        )

                    Expect.isTrue bad.IsRefused "invalid"
                    let! first = manage (ScheduleOp.Add e)
                    Expect.equal first (ScheduleReply.Entries [ e ]) "added"
                    let updated = { e with prompt = "new prompt" }
                    let! _ = manage (ScheduleOp.Add updated)
                    let! listed = manage ScheduleOp.List
                    Expect.equal listed (ScheduleReply.Entries [ updated ]) "persisted update"
                    let! reply = manage (ScheduleOp.Run e.id)
                    let! busy = manage (ScheduleOp.Run e.id)
                    Expect.isTrue busy.IsRefused "single flight"
                    let! body = exchange listener (answer "done")
                    Expect.stringContains body updated.prompt "new input"
                    let! _ = idle client.engine (started reply)
                    let! removed = manage (ScheduleOp.Remove e.id)
                    Expect.equal removed (ScheduleReply.Entries []) "removed"
                    let! missing = manage (ScheduleOp.Run e.id)
                    Expect.isTrue missing.IsRefused "unknown"
                }
        ]

let tests = testList "scheduler" [ cron; timers ]
