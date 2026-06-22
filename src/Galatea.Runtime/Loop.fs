namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open System.Collections.Generic
open Galatea.Core

// A compact snapshot of the loop's live numbers, surfaced to the `status` inward built-in (the shell feeds it after
// each fold; the builtin reads it). Only what the loop alone knows — the rest of status (open sessions, armed wakes,
// the clock, substrate) the App layers on, since those live outside the loop.
type RuntimeStatus =
    { inFlight: int       // result-bearing effects in flight (the pending count)
      openInvokes: int    // the join: tool invokes still awaited
      watermark: int      // the durable watermark (events committed)
      atRest: bool        // nothing in flight ⟺ at rest
      repeats: int        // consecutive identical sustained thoughts (the no-seize count)
      stalled: bool }     // the no-seize reflex tripped (her output stopped advancing)

module RuntimeStatus =
    let empty = { inFlight = 0; openInvokes = 0; watermark = 0; atRest = true; repeats = 0; stalled = false }

// The adapters + tunables the loop runs against. The tunables (budget, recentBound, noSeize, pace) are the
// "settled in code" knobs ARCHITECTURE.md leaves to the shell — none is a conversational ceiling.
type Env =
    { dir: string
      mind: Mind
      memory: Memory
      tools: Tools
      faces: Faces
      clock: Clock
      budget: Budget               // the real attention window assemble trims to
      recentBound: int             // how many recent moments to carry as the volatile tail
      noSeize: int                 // fixed-point repeat threshold (trips only on a non-evolving thought)
      timeout: TimeSpan            // per-port deadline → an honest Faulted, never a frozen being
      pace: unit -> Task<unit>     // compute pacing before a Think: slows, never forbids
      constitution: unit -> Part list // her seeded given (the standing frame), read fresh each think — immutable
      standingSelf: unit -> Part list // her reserved, self-authored standing self, furnished unconditionally by name (her who-I-am-now)
      report: RuntimeStatus -> unit } // surface the live snapshot for the `status` built-in (no-op if unused)

// The shell's live context beyond the folded State: the recent-tail moments and the in-flight invoke→tool map
// (both rebuilt from disk on recovery). Public so a driver can inspect what reached her attention.
type Live =
    { state: State
      wm: int
      recent: Moment list            // oldest-first, bounded to recentBound — the volatile short-term tail
      toolOf: Map<Pending, ToolRef>  // an in-flight Invoke's tool, so its result renders as an attributed Noted
      stalled: bool }                // the no-seize reflex tripped → pause her own-time (armed wakes) until a Perceived, so a fixed point that arms an immediate wake can't re-trigger itself

// The shell's interpreter + single-writer loop. `decide` folds an event into State + Effects; the fold is
// committed; the durable outbox is dispatched through the ports; each result-bearing effect's resolution folds
// back as a `Resolved` event, its outbox entry marked Done only once that `Resolved` is journaled — so a
// crash-suspect effect is re-run on redrive (at-least-once) and a duplicate `Resolved` is absorbed by `decide`.
module Loop =

    [<Literal>]
    let private nonAdvancing = "non-advancing"

    // what a folded event's outbox entry needs after its commit, carried through the work queue so the
    // single-writer loop stays the only thing that mutates the store.
    type private Ack =
        | AckNone               // an external input or an own-time Woke — nothing to settle
        | AckOutbox of string   // a dispatched effect's Resolved — mark its entry Done now it's journaled

    let private faultOf (ex: exn) =
        match ex with
        | :? TimeoutException
        | :? OperationCanceledException -> "timeout"
        | _ -> ex.Message

    // the moment(s) an event contributes to her recent tail. A Think Faulted (its Pending is absent from toolOf)
    // contributes none — the shell surfaces a mind fault as a not-her Notice, never as something she "said".
    let private momentsOf (toolOf: Map<Pending, ToolRef>) (ev: Event) : Moment list =
        match ev with
        | Perceived m -> [ Heard m ]
        | Resolved(_, Thought i) -> i.express |> List.map Said
        | Resolved(p, Invoked o) -> (match Map.tryFind p toolOf with Some t -> [ Noted(t, o) ] | None -> [])
        | Resolved(p, Faulted d) ->
            match Map.tryFind p toolOf with
            | Some t -> [ Noted(t, Refused("no answer — " + d)) ] // a tool gave no answer; she sees it, attributed
            | None -> []
        | Woke _ -> []

    let private trim n xs =
        let len = List.length xs
        if len <= n then xs else xs |> List.skip (len - n)

    // The autonomic compress reflex (Compress.apply), wired to this being's substrate: the char headroom assemble
    // leaves for the recent tail (the givens kept whole), and a summarizer that is the rented Mind under the per-port
    // deadline — a hung/unreachable mind yields no summary, so compress falls back to its mechanical marker and the
    // loop never freezes. Fires only when the tail outgrows the window (else returns it untouched). The mind call here
    // is autonomic (the body's, non-deliberative) and is NEVER journaled — it shapes the view, not her record.
    let private compressRecent (env: Env) (recent: Moment list) : Task<Moment list> =
        let headroom = max 0 (env.budget.chars - Assemble.partsLength (env.constitution ()) - Assemble.partsLength (env.standingSelf ()))
        let summarize (prefix: Moment list) : Task<Part list> =
            task {
                try
                    let! intent = (env.mind.think (Compress.summaryPrompt prefix)).WaitAsync env.timeout
                    let text = intent.express |> String.concat "\n"
                    return (if String.IsNullOrWhiteSpace text then [] else [ Text text ])
                with _ -> return [] // mind unreachable/timeout → mechanical fallback in Compress.apply (still lossless)
            }
        Compress.apply summarize headroom recent

    // furnish her attention for one think: her constitution + her standing self (the two standing givens), always
    // present and never trimmed; her grown memory is NOT auto-furnished — she reaches it via the recall built-in
    // (its results already fold into `recent` as Noted), so attention stays bounded as her lossless memory grows.
    let private attend (env: Env) (live: Live) : Task<Prompt> =
        Task.FromResult(Assemble.assemble env.budget (env.constitution ()) (env.standingSelf ()) live.recent (env.tools.catalog ()))

    // Dispatch one outbox effect. Result-bearing effects (Think/Invoke) return the `Resolved` they fold to (NOT
    // marked Done here — the loop does that once it's journaled); fire-and-forget effects run and settle now. A
    // throwing/timing-out port becomes an honest Faulted, never a hang. The bool is the no-seize signal.
    let private dispatchOne (env: Env) (live: Live) (e: OutboxEntry) : Task<Event option * bool> =
        task {
            let setStatus s = Store.updateOutbox env.dir { e with status = s }
            let inline awaited (t: Task<'a>) = t.WaitAsync env.timeout

            match e.effect with
            | Express expr ->
                do! env.faces.express expr
                setStatus Done
                return None, false
            | Remember edit ->
                do! env.memory.remember edit // fire-and-forget, at-least-once
                setStatus Done
                return None, false
            | Wake at ->
                Store.armWake env.dir at // fire-and-forget, at-least-once; idempotent by Instant, so a redrive re-arms harmlessly
                setStatus Done
                return None, false
            | Invoke(p, call) ->
                setStatus Started
                try
                    let! outcome = awaited (env.tools.invoke call)
                    return Some(Resolved(p, Invoked outcome)), false
                with ex ->
                    return Some(Resolved(p, Faulted(faultOf ex))), false
            | Think p ->
                if live.state.repeats >= env.noSeize then
                    setStatus Started // the reflex ran; the loop settles it once its Resolved is journaled
                    do! env.faces.notify NonAdvancing // a fixed point, surfaced honestly — never forbidden, just rested
                    return Some(Resolved(p, Faulted nonAdvancing)), true
                else
                    setStatus Held // committed, awaiting the compute budget
                    do! env.pace ()
                    setStatus Started
                    try
                        // the cognition path is under the deadline: a hung mind surfaces as a Faulted — the being
                        // never freezes. (attend is pure: the standing frame is read in-memory, no port awaited —
                        // a hung Memory read lives on the recall Invoke path, surfacing as an attributed Faulted.)
                        let! prompt = awaited (attend env live)
                        let! intent = awaited (env.mind.think prompt)
                        return Some(Resolved(p, Thought intent)), false
                    with ex ->
                        do! env.faces.notify MindUnreachable // her mind is unreachable; the body never speaks for her
                        return Some(Resolved(p, Faulted(faultOf ex))), false
        }

    // Dispatch the eligible outbox entries (Queued/Held always; Started only on redrive, at-least-once),
    // returning each result-bearing effect's `(id, Resolved)` and whether the no-seize reflex tripped.
    //
    // A thought's several `Invoke`s are a parallel SET (joined by the AwaitingInvoke count in `pending`, which
    // `decide` discharges order-independently), so they dispatch CONCURRENTLY — her tool calls overlap in wall-clock
    // instead of serializing, while she stays one continuous self: only the slow IO overlaps; State and the ledger
    // are the loop's alone to write, and the results fold back one event at a time. The other effects — Express /
    // Remember / Wake (and a lone Think) — keep emission order. Concurrency is safe at the store, too: each outbox
    // entry is its own file, so concurrent `Started` writes never collide.
    let private dispatchEligible (env: Env) (live: Live) (includeStarted: bool) : Task<(string * Event) list * bool> =
        task {
            let eligible (e: OutboxEntry) =
                e.status = Queued || e.status = Held || (includeStarted && e.status = Started)

            let results = List<string * Event>()
            let mutable stalled = false
            let invokeTasks = List<string * Task<Event option * bool>>()
            for e in Store.readOutbox env.dir |> List.filter eligible do
                match e.effect with
                | Invoke _ -> invokeTasks.Add(e.id, dispatchOne env live e) // the synchronous `Started` write runs now on the loop thread; only the tool IO tail overlaps, awaited together below
                | _ ->
                    let! ev, st = dispatchOne env live e // ordered effects stay serial, in emission order
                    match ev with Some r -> results.Add(e.id, r) | None -> ()
                    if st then stalled <- true
            for (id, t) in invokeTasks do
                let! ev, st = t
                match ev with Some r -> results.Add(id, r) | None -> ()
                if st then stalled <- true
            return List.ofSeq results, stalled
        }

    // Rebuild the live context after a (re)start: the in-flight invoke→tool map from the not-done outbox, and the
    // recent tail by rendering the last `recentBound` ledger events (a restart's tail is thin — her own self-read,
    // over the lossless record, restores depth; this is the dormancy ARCHITECTURE.md's Honest limits names).
    let private rehydrate (env: Env) (state: State) (wm: int) : Live =
        // The Pending→ToolRef attribution lives ONLY in the outbox Invoke entry (the Resolved event carries the Outcome
        // but not the ToolRef), so reconstruct it from ALL outbox Invoke entries still on disk — including Done ones,
        // whose ToolRef is what renders an already-resolved Invoke's `Noted` in the recent tail. (pruneCompleted retains
        // Done entries within the recent window for exactly this; see its call site.) Without this, a tool result would
        // silently vanish from her tail across a restart while Heard/Said survived — an asymmetric working-context loss.
        let toolOf =
            Store.readOutbox env.dir
            |> List.choose (fun e ->
                match e.effect with
                | Invoke(p, c) -> Some(p, c.tool)
                | _ -> None)
            |> Map.ofList

        let recent =
            Store.readLedgerAfter env.dir (max 0 (wm - env.recentBound))
            |> List.collect (fun r -> momentsOf toolOf r.event)
            |> trim env.recentBound

        { state = state; wm = wm; recent = recent; toolOf = toolOf; stalled = false }

    // The compact live snapshot the `status` built-in reads (only what the loop knows; the App adds sessions etc.).
    let private statusOf (live: Live) : RuntimeStatus =
        { inFlight = Map.count live.state.pending
          openInvokes = live.state.pending |> Map.filter (fun _ p -> p = AwaitingInvoke) |> Map.count
          watermark = live.wm
          atRest = not live.state.active
          repeats = live.state.repeats
          stalled = live.stalled }

    // Fold one event: render its moment(s); decide; commit (a pure clock-advance Woke with no effects is NOT
    // journaled, else idle beats grow history unbounded); settle the acked entry; update the live caches; dispatch
    // the newly-committed effects. Returns the new live and the results to fold next.
    let private foldOnce (env: Env) (live: Live) (ack: Ack) (ev: Event) : Task<Live * (Ack * Event) list> =
        task {
            let moments = momentsOf live.toolOf ev
            let state', effs = Decide.decide live.state ev
            let effectlessWoke = List.isEmpty effs && (match ev with Woke _ -> true | _ -> false)
            let ts = let (Instant ms) = env.clock.now () in ms // stamp each committed event (time-ranged recall / point-in-time)
            let wm' = if effectlessWoke then live.wm else Persistence.commit env.dir live.wm ts ev state' effs
            match ack with
            | AckOutbox id -> Store.markDone env.dir id
            | AckNone -> ()

            // A committed Woke is the occasion that discharges any now-due armed wake — disarm AFTER the commit, never
            // before, so a crash in this window leaves the wake armed and it fires LATE on restart (the fire-late
            // policy: at-least-once, never a silent drop). An effectless Woke (folded while she's already busy) earns
            // no commit and no disarm: the wake waits for an idle occasion that actually rouses her.
            match ev with
            | Woke now when not effectlessWoke ->
                let (Instant n) = now
                Store.readWakes env.dir |> List.filter (fun (Instant w) -> w <= n) |> List.iter (Store.disarmWake env.dir)
            | _ -> ()

            let toolOf1 = match ev with Resolved(p, _) -> Map.remove p live.toolOf | _ -> live.toolOf
            let toolOf' =
                effs |> List.fold (fun m -> function Invoke(p, c) -> Map.add p c.tool m | _ -> m) toolOf1
            // the recency tail, count-bounded, then autonomically compressed if it outgrew the attention window
            let! recent' = compressRecent env (trim env.recentBound (live.recent @ moments))
            let stalledBase = match ev with Perceived _ -> false | _ -> live.stalled // new world clears a stall

            let live1 = { state = state'; wm = wm'; recent = recent'; toolOf = toolOf'; stalled = stalledBase }
            let! results, stalledNow = dispatchEligible env live1 false
            // Prune Done entries below the recent WINDOW, not just the watermark: a Done Invoke whose Resolved is still
            // within the last `recentBound` events must keep its outbox entry, the sole carrier of its ToolRef, so that
            // rehydrate can still attribute its `Noted` after a restart. Done entries are never redriven, so retaining
            // them longer is strictly safe (it deletes a subset of what pruning below the watermark would).
            Store.pruneCompleted env.dir (wm' - env.recentBound)
            let live' = { live1 with stalled = stalledBase || stalledNow }
            env.report (statusOf live') // surface the live snapshot for the status built-in
            return live', (results |> List.map (fun (id, e) -> AckOutbox id, e))
        }

    // Drive a batch of events to rest (a turn's own cascade drains before the next queued event) — synchronous and
    // deterministic, the testable core. Rehydrates the live context first.
    let drive (env: Env) (state: State) (wm: int) (events: Event list) : Task<Live> =
        let rec loop (live: Live) queue =
            task {
                match queue with
                | [] -> return live
                | (ack, ev) :: rest ->
                    let! live', results = foldOnce env live ack ev
                    return! loop live' (results @ rest)
            }

        loop (rehydrate env state wm) (events |> List.map (fun e -> AckNone, e))

    // Redrive a prior run's in-flight outbox (Queued/Held/Started) — at-least-once recovery, exposed for tests.
    let redrive (env: Env) (state: State) (wm: int) : Task<Event list> =
        task {
            let! results, _ = dispatchEligible env (rehydrate env state wm) true
            return results |> List.map snd
        }

    // The production single-writer loop. A turn's cascade drains to rest before the next external input is read
    // (the priority discipline, so an input flood can't starve in-flight results). On start it redrives any outbox
    // a previous run left. At rest it blocks for the next input, waking when an armed `Wake` falls due (her
    // self-scheduled own-time — the only spontaneous trigger; there is no imposed heartbeat). Stops on a closed inbox.
    let run (env: Env) (inbox: ChannelReader<Message>) (state0: State) (wm0: int) : Task =
        task {
            let work = Queue<Ack * Event>()
            let mutable live = rehydrate env state0 wm0
            env.report (statusOf live) // an initial snapshot, before the first fold or idle block
            let mutable alive = true

            let nowMs () = let (Instant n) = env.clock.now () in n

            let! redriven, _ = dispatchEligible env live true
            for (id, ev) in redriven do work.Enqueue(AckOutbox id, ev)

            while alive do
                if work.Count > 0 then
                    let ack, ev = work.Dequeue()
                    let! live', results = foldOnce env live ack ev
                    live <- live'
                    for r in results do work.Enqueue r
                else
                    // at rest — her own time is her armed wakes (no imposed beat). Fire a due one as a `Woke` (an
                    // occasion she answers, the body never naming the topic), else block for the next input until the
                    // earliest armed wake falls due. A fixed-point stall pauses own-time (so an immediate wake can't
                    // re-trigger the loop); a Perceived clears the stall.
                    let now = nowMs ()
                    let armed = if live.stalled then [] else Store.readWakes env.dir // read once per idle pass (this branch blocks afterwards, so it's not a spin)
                    let dueWake = armed |> List.exists (fun (Instant w) -> w <= now)
                    if dueWake then
                        // fire ONE own-time occasion. A slept host can leave several wakes past-due at once; the Woke
                        // carries no topic, so they collapse to one rousing (fire-late). The DISARM happens after that
                        // Woke commits (in foldOnce), never here — so a crash before the commit leaves the wake armed
                        // and it simply fires late, never silently dropped.
                        work.Enqueue(AckNone, Woke(env.clock.now ()))
                    else
                        let nextWake = armed |> List.fold (fun acc (Instant w) -> min acc w) Int64.MaxValue
                        use cts = new CancellationTokenSource()
                        if nextWake <> Int64.MaxValue then
                            cts.CancelAfter(int (min (max 1L (nextWake - now)) (int64 Int32.MaxValue)))
                        try
                            let! more = inbox.WaitToReadAsync(cts.Token).AsTask()
                            if not more then alive <- false
                            else
                                let! m = inbox.ReadAsync().AsTask()
                                work.Enqueue(AckNone, Perceived m)
                        with :? OperationCanceledException -> () // a wake deadline hit → loop to fire the due Woke
        }
