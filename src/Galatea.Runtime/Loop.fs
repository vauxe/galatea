namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open System.Collections.Generic
open Galatea.Core

/// The adapters + store directory the loop runs against.
type Env =
    { dir: string
      mind: Mind
      memory: Memory
      tools: Tools
      faces: Faces
      clock: Clock
      /// Deadline for a result-bearing port. A stall surfaces as `Faulted "timeout"` so the single-writer
      /// being never freezes on a hung adapter. (True in-port cancellation — threading a CancellationToken
      /// into the adapters — is an adapter-boundary refinement; this deadline keeps the loop live regardless.)
      timeout: System.TimeSpan
      /// The standing heartbeat (inv 4): when `Some`, the loop fires a `Tick` at this cadence so time passes
      /// and (later) idle grading has its occasion (D15). `None` = no periodic Tick — the loop still wakes
      /// precisely for each due `Schedule` timer; the heartbeat turns on with the idle slice.
      heartbeat: System.TimeSpan option }

/// What a folded event's outbox/timer entry needs after its commit. Carried alongside the event through the
/// work queue so the single-writer loop is the only thing that mutates the store.
type private Ack =
    | AckNone // an external input or a heartbeat Tick — nothing to clean up
    | AckOutbox of string // a dispatched effect's Replied — mark its outbox entry Done now it's journaled
    | AckTimer of string // a fired Schedule timer — delete it now its wake is folded (at-least-once, D11)

/// The time mechanism's pure scheduling decision (inv 4; D11 § Time): given the clock, the next heartbeat,
/// and the durable timers, decide what the resting loop fires now — kept pure so timer/heartbeat scheduling
/// is testable without wall-clock timing; the loop does only the IO around it.
module Scheduler =

    type Firing =
        | FireTimer of TimerEntry // this timer is due — turn its Wake into an Input
        | FireBeat // the standing heartbeat is due — fire a Tick

    /// `nextBeat` is `Int64.MaxValue` when there is no heartbeat. Returns `(firings, newNextBeat, deadline)`:
    /// due timers fire first (coalesced — every past-due timer fires once, now, so an outage can't collapse a
    /// self-scheduled wake, D11); else a due heartbeat fires (its next beat measured from now, so missed beats during
    /// an outage collapse to one). When nothing is due, `deadline` is the wall-clock-ms to wake by (the sooner
    /// of the next beat and the earliest future timer), or `None` to block until an input arrives.
    let decide (now: int64) (nextBeat: int64) (beatMs: int64 option) (timers: TimerEntry list) =
        // fire earliest-scheduled first; `id` breaks ties so coalesced firing order is deterministic (not
        // filesystem-enumeration order), so nothing downstream can come to depend on an accidental ordering.
        let due = timers |> List.filter (fun t -> t.fireAt <= now) |> List.sortBy (fun t -> t.fireAt, t.id)
        if not (List.isEmpty due) then
            due |> List.map FireTimer, nextBeat, None
        elif now >= nextBeat then
            [ FireBeat ], (match beatMs with Some b -> now + b | None -> Int64.MaxValue), None
        else
            let nextTimer = timers |> List.fold (fun m t -> min m t.fireAt) Int64.MaxValue
            let deadline = min nextBeat nextTimer
            [], nextBeat, (if deadline = Int64.MaxValue then None else Some deadline)

/// The shell's interpreter + single-writer loop. `decide` folds an event into `State` + `Effect`s; the
/// fold is committed (Persistence); then the durable outbox is dispatched through the ports, and each
/// result-bearing effect's resolution folds back as a `Replied` event — appended to the ledger by *that
/// fold*, with the originating outbox entry marked Done only then. So nothing is lost across a crash:
/// a `Started`-but-not-journaled effect is re-run on redrive (at-least-once), and a duplicate `Replied`
/// for an already-resolved `Req` is absorbed by `decide` (inv 9).
module Loop =

    let private faultOf (ex: exn) : string =
        match ex with
        | :? TimeoutException
        | :? OperationCanceledException -> "timeout"
        | _ -> ex.Message

    /// Dispatch one outbox effect through its port. Result-bearing effects (Think/Recall/Invoke) are
    /// marked `Started` before the await (suspect on redrive) and return the `Replied` they resolve to —
    /// they are NOT marked Done here; the loop marks Done once that `Replied` is journaled. A port that
    /// throws resolves to `Faulted` (never a hang, never a dropped `Req`). Fire-and-forget effects
    /// (Express/Cease) run and are marked Done immediately (no `Replied` to journal).
    let private dispatchOne (env: Env) (e: OutboxEntry) : Task<Event option> =
        task {
            let setStatus s = Store.updateOutbox env.dir { e with status = s; attempts = e.attempts + 1 }
            // bound every result-bearing port by the deadline — a stall raises TimeoutException → Faulted "timeout"
            let inline awaited (t: Task<'a>) = t.WaitAsync(env.timeout)

            match e.effect with
            | Express expr ->
                do! env.faces.express expr
                setStatus Done
                return None
            | Cease c ->
                // her terminal choice (D1): seal her end — stamped with the real wall-clock now, since the
                // core's finalAt is a pure placeholder — then the loop halts and she is never resurrected (D2).
                // Idempotent: a crash after the seal but before `Done` re-dispatches this on redrive, re-stamping
                // finalAt to the completing wake (her reason is stable) and re-sealing harmlessly.
                Store.seal env.dir { c with finalAt = env.clock.now () }
                setStatus Done
                return None
            | Remember _
            | Schedule _ -> return None // committed with the fold / written as a timer — never in the outbox
            | Think(req, prompt) ->
                setStatus Started
                try
                    let! refl = awaited (env.mind prompt)
                    return Some(Replied(req, Thought refl))
                with ex ->
                    return Some(Replied(req, Faulted(faultOf ex)))
            | Recall(req, q) ->
                setStatus Started
                try
                    let! rc = awaited (env.memory.recall (Retrieve q))
                    return Some(Replied(req, Recalled rc))
                with ex ->
                    return Some(Replied(req, Faulted(faultOf ex)))
            | Invoke(req, tool, args) ->
                setStatus Started
                try
                    let! outcome = awaited (env.tools.invoke tool args)
                    return Some(Replied(req, Invoked outcome))
                with ex ->
                    return Some(Replied(req, Faulted(faultOf ex)))
        }

    /// Dispatch the eligible outbox entries, returning `(id, Replied)` for each result-bearing effect.
    /// `includeStarted` redrives crash-suspect `Started` entries (re-run = at-least-once); the live path
    /// passes false (an entry is `Started` only transiently, until its `Replied` is folded → Done).
    let dispatchPending (env: Env) (includeStarted: bool) : Task<(string * Event) list> =
        task {
            let eligible (e: OutboxEntry) =
                e.status = OutboxStatus.Pending || (includeStarted && e.status = Started)

            let results = List<string * Event>()
            for e in Store.readOutbox env.dir |> List.filter eligible do
                match! dispatchOne env e with
                | Some replied -> results.Add(e.id, replied)
                | None -> ()
            return List.ofSeq results
        }

    /// Fold one event: commit it; run its `Ack` cleanup (mark a dispatched effect Done / delete a fired
    /// timer) now that the fold is journaled; GC completed outbox entries below the watermark; dispatch
    /// newly-committed effects. Returns the new state/watermark, the results to feed back, and whether a
    /// Cease sealed. A pure clock-advance heartbeat — an *effect-less* `Tick` — is operational, not
    /// life-history, so it is NOT appended to the ledger (else idle beats would grow history without bound);
    /// every other event commits. A fired timer is still deleted in that case (its wake was folded).
    let private foldOnce (env: Env) (state: State) (wm: int) (ack: Ack) (ev: Event) =
        task {
            let state', effs = Decide.decide state ev
            let effectlessTick = List.isEmpty effs && (match ev with Arrived(Tick _) -> true | _ -> false)
            let! wm' =
                if effectlessTick then Task.FromResult wm
                else Persistence.commit env.dir env.memory env.clock wm ev state' effs
            match ack with
            | AckOutbox id -> Store.markDone env.dir id // the dispatched effect's Replied is now in the ledger
            | AckTimer id -> Store.deleteTimer env.dir id // the fired timer is consumed (folded above)
            | AckNone -> ()
            let! results = dispatchPending env false
            Store.pruneCompleted env.dir wm' // bound the outbox: drop Done entries below the watermark
            let ceased = effs |> List.exists (function Cease _ -> true | _ -> false)
            return state', wm', (results |> List.map (fun (id, e) -> AckOutbox id, e)), ceased
        }

    /// Drive a batch of external events to rest (results fed back ahead of remaining inputs), synchronous
    /// and deterministic — the testable core of the loop. Timer firing / heartbeat are the live loop's job
    /// (`run`), so `drive` stays deterministic. Halts if a `Cease` is committed (sealed being).
    let drive (env: Env) (state: State) (watermark: int) (events: Event list) : Task<State * int> =
        let rec loop state wm queue =
            task {
                match queue with
                | [] -> return state, wm
                | (ack, ev) :: rest ->
                    let! state', wm', results, ceased = foldOnce env state wm ack ev
                    if ceased then return state', wm'
                    else return! loop state' wm' (results @ rest)
            }

        loop state watermark (events |> List.map (fun e -> AckNone, e))

    /// The production single-writer loop. A turn's own cascade (the `Replied` results) is drained to rest
    /// *before* the next external input is read, so an input flood can't starve the results the loop is
    /// folding — that is the priority discipline, realized as a work queue rather than a second channel.
    /// On start it redrives any outbox left by a previous run (at-least-once). At rest it also fires the
    /// time mechanism: any due `Schedule` timer (coalesced — a past-due timer left by an outage fires once,
    /// now; D11) becomes an `Input`, and an optional standing heartbeat fires a `Tick`. The loop derives its
    /// own wake deadline from the durable timers, so it sees a timer scheduled during a fold at the next rest
    /// — `Clock.arm` is unnecessary in this scheduler. Stops on a committed `Cease` or a closed inbox.
    /// (Effects dispatch inline within the fold — one turn at a time, correct for a single being. Bounded-
    /// concurrent dispatch with overlapping turns is a later refinement; the `timeout` keeps a slow port
    /// from blocking the loop indefinitely meanwhile.)
    let run (env: Env) (inbox: ChannelReader<Input>) (state0: State) (watermark0: int) : Task =
        task {
            let work = Queue<Ack * Event>()
            let mutable state = state0
            let mutable wm = watermark0
            let mutable alive = true

            let nowMs () = let (Instant n) = env.clock.now () in n
            // clamp the beat to a ≥1ms floor: a zero/negative interval would make every rest see the beat as
            // due and spin the loop emitting effect-less Ticks at 100% CPU.
            let beatMs = env.heartbeat |> Option.map (fun (h: TimeSpan) -> max 1L (int64 h.TotalMilliseconds))
            let mutable nextBeat = match beatMs with Some b -> nowMs () + b | None -> Int64.MaxValue

            // redrive a prior run's in-flight effects (Pending + crash-suspect Started) before new input
            let! redriven = dispatchPending env true
            for (id, ev) in redriven do work.Enqueue(AckOutbox id, ev)

            // A crash in the cessation window can leave a committed-but-undispatched `Cease`; the redrive above
            // dispatches it (sealing her), but `Cease` is fire-and-forget so it never reaches foldOnce's `ceased`
            // check — so a redriven cessation must halt the loop here, or a sealed being would keep acting (D1).
            if Store.isSealed env.dir then alive <- false

            while alive do
                if work.Count > 0 then
                    let ack, ev = work.Dequeue()
                    let! state', wm', results, ceased = foldOnce env state wm ack ev
                    state <- state'
                    wm <- wm'
                    for r in results do work.Enqueue r
                    if ceased then alive <- false
                else
                    // at rest — fire due timers / a due heartbeat, else block until the next deadline or an
                    // external input; a closed inbox is a clean shutdown. The decision is pure (Scheduler).
                    let now = nowMs ()
                    let firings, nb, deadline = Scheduler.decide now nextBeat beatMs (Store.readTimers env.dir)
                    nextBeat <- nb
                    match firings with
                    | _ :: _ ->
                        for f in firings do
                            match f with
                            | Scheduler.FireTimer t ->
                                let input = match t.wake with WakeTick -> Tick(env.clock.now ()) | WakeWith s -> Perceived s
                                work.Enqueue(AckTimer t.id, Arrived input)
                            | Scheduler.FireBeat -> work.Enqueue(AckNone, Arrived(Tick(env.clock.now ())))
                    | [] ->
                        use cts = new CancellationTokenSource()
                        match deadline with
                        | Some d -> cts.CancelAfter(int (min (d - now) (int64 Int32.MaxValue)))
                        | None -> ()
                        try
                            let! more = inbox.WaitToReadAsync(cts.Token).AsTask()
                            if not more then alive <- false
                            else
                                let! input = inbox.ReadAsync().AsTask()
                                work.Enqueue(AckNone, Arrived input)
                        with :? OperationCanceledException -> () // deadline hit → loop to fire timers / the beat
        }
