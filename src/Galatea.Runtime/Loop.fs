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
      /// and the minimal idle (D15) has its occasion — a `Tick` after a lull becomes an open turn. `None`
      /// disables the periodic Tick (tests drive time explicitly). Time's only primitive — no precise scheduling.
      heartbeat: System.TimeSpan option }

/// What a folded event's outbox entry needs after its commit. Carried alongside the event through the work
/// queue so the single-writer loop is the only thing that mutates the store.
type private Ack =
    | AckNone // an external input or a heartbeat Tick — nothing to clean up
    | AckOutbox of string // a dispatched effect's Replied — mark its outbox entry Done now it's journaled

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
            let setStatus s = Store.updateOutbox env.dir { e with status = s }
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
            | Remember _ -> return None // committed with the fold — never in the outbox
            | Think(req, prompt) ->
                setStatus Started
                try
                    let! intent = awaited (env.mind prompt)
                    return Some(Replied(req, Thought intent))
                with ex ->
                    // her mind is unreachable: `decide` closes the turn without fabricating a reply (it never
                    // speaks for her). The shell says so as a not-her `Notice`, so the person isn't left silent.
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

    /// Fold one event: commit it; if it was a dispatched result, mark its outbox entry Done now the fold is
    /// journaled; GC completed outbox entries below the watermark; dispatch newly-committed effects. Returns
    /// the new state/watermark, the results to feed back, and whether a Cease sealed. A pure clock-advance
    /// heartbeat — an *effect-less* `Tick` — is operational, not life-history, so it is NOT appended to the
    /// ledger (else idle beats would grow history without bound); every other event commits.
    let private foldOnce (env: Env) (state: State) (wm: int) (ack: Ack) (ev: Event) =
        task {
            let state', effs = Decide.decide state ev
            let effectlessTick = List.isEmpty effs && (match ev with Arrived(Tick _) -> true | _ -> false)
            let! wm' =
                if effectlessTick then Task.FromResult wm
                else Persistence.commit env.dir env.memory wm ev state' effs
            match ack with
            | AckOutbox id -> Store.markDone env.dir id // the dispatched effect's Replied is now in the ledger
            | AckNone -> ()
            let! results = dispatchPending env false
            Store.pruneCompleted env.dir wm' // bound the outbox: drop Done entries below the watermark
            let ceased = effs |> List.exists (function Cease _ -> true | _ -> false)
            return state', wm', (results |> List.map (fun (id, e) -> AckOutbox id, e)), ceased
        }

    /// Drive a batch of external events to rest (results fed back ahead of remaining inputs), synchronous
    /// and deterministic — the testable core of the loop. The heartbeat is the live loop's job (`run`),
    /// so `drive` stays deterministic. Halts if a `Cease` is committed (sealed being).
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
    /// On start it redrives any outbox left by a previous run (at-least-once). At rest it blocks for the next
    /// external input, waking on its own at the standing heartbeat (if set) to fire a `Tick` so time passes.
    /// Stops on a committed `Cease` or a closed inbox.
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
            // clamp the beat to a ≥1ms floor: a zero/negative interval would spin the loop firing Ticks at 100% CPU.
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
                    // at rest — fire a due heartbeat `Tick`, else block for the next external input until the
                    // next beat; a closed inbox is a clean shutdown.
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
