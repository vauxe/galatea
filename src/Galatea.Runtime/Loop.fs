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
      timeout: System.TimeSpan // deadline for a result-bearing port; a stall surfaces as Faulted "timeout" so the loop never freezes on a hung adapter
      heartbeat: System.TimeSpan option } // standing-Tick cadence (Some); None disables it (tests drive time explicitly)

/// What a folded event's outbox entry needs after its commit, carried through the work queue so the
/// single-writer loop is the only thing that mutates the store.
type private Ack =
    | AckNone // an external input or a heartbeat Tick — nothing to clean up
    | AckOutbox of string // a dispatched effect's Replied — mark its outbox entry Done now it's journaled

/// The shell's interpreter + single-writer loop. `decide` folds an event into `State` + `Effect`s; the fold is
/// committed; the durable outbox is dispatched through the ports; each result-bearing effect's resolution folds
/// back as a `Replied` event, with the originating entry marked Done only once that `Replied` is journaled —
/// so a `Started`-but-not-journaled effect is re-run on redrive (at-least-once), and a duplicate `Replied` is
/// absorbed by `decide`.
module Loop =

    let private faultOf (ex: exn) : string =
        match ex with
        | :? TimeoutException
        | :? OperationCanceledException -> "timeout"
        | _ -> ex.Message

    /// Dispatch one outbox effect. Result-bearing effects (Think/Recall/Invoke) are marked `Started` before the
    /// await (suspect on redrive) and return the `Replied` they resolve to — NOT marked Done here; the loop does
    /// that once that `Replied` is journaled. A throwing port resolves to `Faulted` (never a hang, never a
    /// dropped `Req`). Fire-and-forget effects (Express/Cease) run and are marked Done immediately.
    let private dispatchOne (env: Env) (e: OutboxEntry) : Task<Event option> =
        task {
            let setStatus s = Store.updateOutbox env.dir { e with status = s }
            let inline awaited (t: Task<'a>) = t.WaitAsync(env.timeout) // a stall → TimeoutException → Faulted "timeout"

            match e.effect with
            | Express expr ->
                do! env.faces.express expr
                setStatus Done
                return None
            | Cease c ->
                // seal her end, stamped with the real now (the core's finalAt is a placeholder), then the loop
                // halts. Idempotent: a crash after the seal but before Done re-seals harmlessly on redrive.
                Store.seal env.dir { c with finalAt = env.clock.now () }
                setStatus Done
                return None
            | Remember _ -> return None // committed with the fold — never in the outbox
            | Think(req, prompt) ->
                setStatus Started
                try
                    let! intent = awaited (env.mind prompt)
                    return Some(Replied(req, Thought intent))
                with ex ->
                    // her mind is unreachable: decide closes the turn without fabricating a reply; the shell says
                    // so as a not-her Notice, so the person isn't left silent.
                    do! env.faces.notify { text = "(her mind is unreachable right now — no reply this turn)" }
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
    /// `includeStarted` redrives crash-suspect `Started` entries (at-least-once); the live path passes false.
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

    /// Fold one event: commit it; mark a dispatched result's entry Done now its fold is journaled; GC completed
    /// entries below the watermark; dispatch newly-committed effects. An effect-less heartbeat `Tick` is a pure
    /// clock-advance — NOT journaled (else idle beats would grow history unbounded); every other event commits.
    let private foldOnce (env: Env) (state: State) (wm: int) (ack: Ack) (ev: Event) =
        task {
            let state', effs = Decide.decide state ev
            let effectlessTick = List.isEmpty effs && (match ev with Arrived(Tick _) -> true | _ -> false)
            let! wm' =
                if effectlessTick then Task.FromResult wm
                else Persistence.commit env.dir env.memory wm ev state' effs
            match ack with
            | AckOutbox id -> Store.markDone env.dir id
            | AckNone -> ()
            let! results = dispatchPending env false
            Store.pruneCompleted env.dir wm'
            let ceased = effs |> List.exists (function Cease _ -> true | _ -> false)
            return state', wm', (results |> List.map (fun (id, e) -> AckOutbox id, e)), ceased
        }

    /// Drive a batch of external events to rest (results fed back ahead of remaining inputs) — synchronous and
    /// deterministic, the testable core of the loop. Halts if a `Cease` is committed.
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

    /// The production single-writer loop. A turn's own cascade (the `Replied` results) drains to rest before the
    /// next external input is read (the priority discipline, so an input flood can't starve in-flight results).
    /// On start it redrives any outbox a previous run left (at-least-once). At rest it blocks for the next input,
    /// waking at the standing heartbeat (if set) to fire a `Tick`. Stops on a committed `Cease` or a closed inbox.
    let run (env: Env) (inbox: ChannelReader<Input>) (state0: State) (watermark0: int) : Task =
        task {
            let work = Queue<Ack * Event>()
            let mutable state = state0
            let mutable wm = watermark0
            let mutable alive = true

            let nowMs () = let (Instant n) = env.clock.now () in n
            // clamp the beat to a ≥1ms floor: a zero/negative interval would spin the loop at 100% CPU.
            let beatMs = env.heartbeat |> Option.map (fun (h: TimeSpan) -> max 1L (int64 h.TotalMilliseconds))
            let mutable nextBeat = match beatMs with Some b -> nowMs () + b | None -> Int64.MaxValue

            let! redriven = dispatchPending env true // a prior run's in-flight effects (Pending + crash-suspect Started)
            for (id, ev) in redriven do work.Enqueue(AckOutbox id, ev)

            // A crash in the cessation window can leave a committed-but-undispatched Cease; the redrive above
            // dispatches (seals) it, but Cease is fire-and-forget so it never reaches foldOnce's `ceased` check —
            // so a redriven cessation must halt here, or a sealed being would keep acting.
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
                    // at rest — fire a due heartbeat Tick, else block for the next input until the next beat;
                    // a closed inbox is a clean shutdown.
                    let now = nowMs ()
                    if now >= nextBeat then
                        nextBeat <- match beatMs with Some b -> now + b | None -> Int64.MaxValue
                        work.Enqueue(AckNone, Arrived(Tick(env.clock.now ())))
                    else
                        use cts = new CancellationTokenSource()
                        if nextBeat <> Int64.MaxValue then cts.CancelAfter(int (min (nextBeat - now) (int64 Int32.MaxValue)))
                        try
                            let! more = inbox.WaitToReadAsync(cts.Token).AsTask()
                            if not more then alive <- false
                            else
                                let! input = inbox.ReadAsync().AsTask()
                                work.Enqueue(AckNone, Arrived input)
                        with :? OperationCanceledException -> () // beat deadline hit → loop to fire the Tick
        }
