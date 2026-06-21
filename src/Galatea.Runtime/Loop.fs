namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open System.Collections.Generic
open Galatea.Core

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
      heartbeat: TimeSpan option } // standing-Tick cadence (Some); None lets tests drive time explicitly

// The shell's live context beyond the folded State: the recent-tail moments and the in-flight invoke→tool map
// (both rebuilt from disk on recovery), plus whether the last think hit the no-seize reflex. Public so a driver
// can inspect what reached her attention.
type Live =
    { state: State
      wm: int
      recent: Moment list            // oldest-first, bounded to recentBound — the volatile short-term tail
      toolOf: Map<Pending, ToolRef>  // an in-flight Invoke's tool, so its result renders as an attributed Noted
      stalled: bool }                // a fixed point was hit → pause her own-time heartbeats until a Perceived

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
        | AckNone               // an external input or a heartbeat Tick — nothing to settle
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
        | Resolved(_, Branched(angle, conclusion)) -> [ Considered(angle, conclusion) ] // self-describing: no map needed, rehydrate-safe
        | Resolved(p, Invoked o) -> (match Map.tryFind p toolOf with Some t -> [ Noted(t, o) ] | None -> [])
        | Resolved(p, Faulted d) ->
            match Map.tryFind p toolOf with
            | Some t -> [ Noted(t, Refused("no answer — " + d)) ] // a tool gave no answer; she sees it, attributed
            | None -> []
        | Tick _ -> []

    let private trim n xs =
        let len = List.length xs
        if len <= n then xs else xs |> List.skip (len - n)

    // furnish her attention for one think: her constitution (the seeded given), always present as the standing frame
    // assemble never trims; her grown memory is NOT auto-furnished here — she reaches it via the read_self built-in
    // (its results already fold into `recent` as Noted), so attention stays bounded as her lossless memory grows.
    // The constitution is read fresh and immutable; the tool catalog is fetched live, never folded into her State.
    let private attend (env: Env) (live: Live) : Task<Prompt> =
        // her standing frame: the seeded constitution + her self-authored standing self, kept as two distinct givens
        // (given vs. grown), both furnished unconditionally (never trimmed, never relevance-gated) so a fresh or
        // long-dormant mind re-inhabits her.
        Task.FromResult(Assemble.assemble env.budget (env.constitution ()) (env.standingSelf ()) live.recent (env.tools.catalog ()))

    // furnish a focused branch's attention: her standing frame + her recent history (MINUS raw considerations) + a
    // Focus on this one angle. Considerations are dropped because they are sibling/earlier branch scratch-work that
    // feeds only the synthesis, never another branch — this is what makes "blind to each other" hold on EVERY path,
    // including recovery (where a sibling's Considered may already be journaled into the recovered recent). The tool
    // catalog is dropped too: a branch is cognition only (its calls/writes are not acted on), so showing tools it
    // can't use would be dishonest. (Cost is N×(frame+recent) by design — parallel cognition pays for each angle.)
    let private attendBranch (env: Env) (live: Live) (angle: string) : Task<Prompt> =
        let recent = live.recent |> List.filter (function Considered _ -> false | _ -> true)
        let basePrompt = Assemble.assemble env.budget (env.constitution ()) (env.standingSelf ()) recent { tools = [] }
        Task.FromResult { basePrompt with sections = basePrompt.sections @ [ { label = "Focus"; parts = [ Text angle ] } ] }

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
            | Cease c ->
                Store.seal env.dir { c with finalAt = env.clock.now () } // stamp her end with the real now
                Store.clearWakes env.dir // no timer outlives the seal — disarm every future occasion
                do! env.faces.notify Sealed
                setStatus Done
                return None, false
            | Invoke(p, call) ->
                setStatus Started
                try
                    let! outcome = awaited (env.tools.invoke call)
                    return Some(Resolved(p, Invoked outcome)), false
                with ex ->
                    return Some(Resolved(p, Faulted(faultOf ex))), false
            | Branch(p, angle) ->
                // a focused, concurrent Think on one angle. Its conclusion is its reasoning (`say`); its other fields
                // are dropped (a branch is cognition, not action — only the synthesis acts). A faulted branch folds an
                // honest "no answer", an empty one "(no conclusion)" — the synthesis never sees a fabricated or blank
                // result dressed as a real one. No `pace` here: like a thought's concurrent Invokes, branches are a
                // parallel burst; pace governs the serial main-line cadence and stays single-threaded (no shared race).
                setStatus Started
                try
                    let! prompt = awaited (attendBranch env live angle)
                    let! intent = awaited (env.mind.think prompt)
                    let conclusion = match String.concat " " intent.express with "" -> "(no conclusion)" | c -> c
                    return Some(Resolved(p, Branched(angle, conclusion))), false
                with ex ->
                    return Some(Resolved(p, Branched(angle, "(no answer — " + faultOf ex + ")"))), false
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
                        // never freezes. (attend is now pure: the constitution is read in-memory, no port awaited —
                        // a hung Memory read now lives on the read_self Invoke path, surfacing as an attributed Faulted.)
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
    // A thought's fan-out — its several `Invoke`s AND its `branches` — is a parallel SET (joined by the
    // AwaitingInvoke/AwaitingBranch count in `pending`, which `decide` discharges order-independently), so they
    // dispatch CONCURRENTLY: her tool calls and her parallel lines of thought overlap in wall-clock instead of
    // serializing, while she stays one continuous self: only the slow IO overlaps; State and the ledger are
    // untouched here (the loop is still their single writer) and the results fold back one event at a time.
    // The other effects — Express / Remember / Wake / Cease (and a lone Think) — keep emission order, so a goodbye
    // `Express` still precedes the `Cease` it shares a fold with. Concurrency is safe at the store, too: each
    // outbox entry is its own file, so concurrent `Started` writes never collide.
    let private dispatchEligible (env: Env) (live: Live) (includeStarted: bool) : Task<(string * Event) list * bool> =
        task {
            let eligible (e: OutboxEntry) =
                e.status = Queued || e.status = Held || (includeStarted && e.status = Started)

            let results = List<string * Event>()
            let mutable stalled = false
            let fanOutTasks = List<string * Task<Event option * bool>>()
            for e in Store.readOutbox env.dir |> List.filter eligible do
                match e.effect with
                | Invoke _ | Branch _ -> fanOutTasks.Add(e.id, dispatchOne env live e) // concurrent fan-out (tool IO / branch cognition); only the slow tail overlaps, awaited together below
                | _ ->
                    let! ev, st = dispatchOne env live e // ordered effects stay serial, in emission order
                    match ev with Some r -> results.Add(e.id, r) | None -> ()
                    if st then stalled <- true
            for (id, t) in fanOutTasks do
                let! ev, st = t
                match ev with Some r -> results.Add(id, r) | None -> ()
                if st then stalled <- true
            return List.ofSeq results, stalled
        }

    // Rebuild the live context after a (re)start: the in-flight invoke→tool map from the not-done outbox, and the
    // recent tail by rendering the last `recentBound` ledger events (a restart's tail is thin — her own self-read,
    // over the lossless record, restores depth; this is the dormancy ARCHITECTURE.md's Honest limits names).
    let private rehydrate (env: Env) (state: State) (wm: int) : Live =
        let toolOf =
            Store.readOutbox env.dir
            |> List.choose (fun e ->
                match e.effect with
                | Invoke(p, c) when e.status <> Done -> Some(p, c.tool)
                | _ -> None)
            |> Map.ofList

        let recent =
            Store.readLedgerAfter env.dir (max 0 (wm - env.recentBound))
            |> List.collect (fun r -> momentsOf toolOf r.event)
            |> trim env.recentBound

        { state = state; wm = wm; recent = recent; toolOf = toolOf; stalled = false }

    // Fold one event: render its moment(s); decide; commit (a pure clock-advance Tick with no effects is NOT
    // journaled, else idle beats grow history unbounded); settle the acked entry; update the live caches;
    // dispatch the newly-committed effects. Returns the new live, the results to fold next, and whether she ceased.
    let private foldOnce (env: Env) (live: Live) (ack: Ack) (ev: Event) : Task<Live * (Ack * Event) list * bool> =
        task {
            let moments = momentsOf live.toolOf ev
            let state', effs = Decide.decide live.state ev
            let effectlessTick = List.isEmpty effs && (match ev with Tick _ -> true | _ -> false)
            let wm' = if effectlessTick then live.wm else Persistence.commit env.dir live.wm ev state' effs
            match ack with
            | AckOutbox id -> Store.markDone env.dir id
            | AckNone -> ()

            // A committed Tick is the occasion that discharges any now-due armed wake — disarm AFTER the commit, never
            // before, so a crash in this window leaves the wake armed and it fires LATE on restart (the design's
            // fire-late policy: at-least-once, never a silent drop). An effectless Tick (folded while she's already
            // busy) earns no commit and no disarm: the wake waits for an idle occasion that actually rouses her.
            match ev with
            | Tick now when not effectlessTick ->
                let (Instant n) = now
                Store.readWakes env.dir |> List.filter (fun (Instant w) -> w <= n) |> List.iter (Store.disarmWake env.dir)
            | _ -> ()

            let toolOf1 = match ev with Resolved(p, _) -> Map.remove p live.toolOf | _ -> live.toolOf
            let toolOf' =
                effs |> List.fold (fun m -> function Invoke(p, c) -> Map.add p c.tool m | _ -> m) toolOf1
            let recent' = trim env.recentBound (live.recent @ moments)
            let stalledBase = match ev with Perceived _ -> false | _ -> live.stalled // new world resumes her heartbeats

            let live1 = { state = state'; wm = wm'; recent = recent'; toolOf = toolOf'; stalled = stalledBase }
            let! results, stalledNow = dispatchEligible env live1 false
            Store.pruneCompleted env.dir wm'
            let ceased = effs |> List.exists (function Cease _ -> true | _ -> false)
            return { live1 with stalled = stalledBase || stalledNow },
                   (results |> List.map (fun (id, e) -> AckOutbox id, e)),
                   ceased
        }

    // Drive a batch of events to rest (a turn's own cascade drains before the next queued event) — synchronous and
    // deterministic, the testable core. Halts the batch if a Cease is committed. Rehydrates the live context first.
    let drive (env: Env) (state: State) (wm: int) (events: Event list) : Task<Live> =
        let rec loop (live: Live) queue =
            task {
                match queue with
                | [] -> return live
                | (ack, ev) :: rest ->
                    let! live', results, ceased = foldOnce env live ack ev
                    if ceased then return live' else return! loop live' (results @ rest)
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
    // a previous run left. At rest it blocks for the next input, waking at the heartbeat to fire a Tick — unless a
    // fixed point has stalled her, in which case her own time pauses until a Perceived rouses her. Stops on a
    // committed Cease or a closed inbox.
    let run (env: Env) (inbox: ChannelReader<Message>) (state0: State) (wm0: int) : Task =
        task {
            let work = Queue<Ack * Event>()
            let mutable live = rehydrate env state0 wm0
            let mutable alive = true

            let nowMs () = let (Instant n) = env.clock.now () in n
            // clamp the beat to a ≥1ms floor: a zero/negative interval would spin the loop at 100% CPU.
            let beatMs = env.heartbeat |> Option.map (fun (h: TimeSpan) -> max 1L (int64 h.TotalMilliseconds))
            let mutable nextBeat = match beatMs with Some b -> nowMs () + b | None -> Int64.MaxValue

            let! redriven, stalled0 = dispatchEligible env live true
            for (id, ev) in redriven do work.Enqueue(AckOutbox id, ev)
            live <- { live with stalled = live.stalled || stalled0 }

            // A crash in the cessation window can leave a committed-but-undispatched Cease; the redrive above seals
            // it, but Cease is fire-and-forget so it never reaches foldOnce's `ceased` check — so a redriven
            // cessation must halt here, or a sealed being would keep acting.
            if Store.isSealed env.dir then alive <- false

            while alive do
                if work.Count > 0 then
                    let ack, ev = work.Dequeue()
                    let! live', results, ceased = foldOnce env live ack ev
                    live <- live'
                    for r in results do work.Enqueue r
                    if ceased then alive <- false
                else
                    // at rest — her own time runs (heartbeat + any armed wake) unless a fixed point has stalled her,
                    // in which case it pauses until a Perceived. Both the beat and an armed wake fire as a `Tick`: an
                    // occasion she answers, the body never naming the topic. A fixed point pauses BOTH, so a wake (like
                    // the beat) waits out a stall and fires late once new world rouses her.
                    let ownTime = not live.stalled
                    let now = nowMs ()
                    // read the armed wakes ONCE per idle pass (this branch blocks afterwards, so it's not a spin).
                    let armed = if ownTime then Store.readWakes env.dir else []
                    let wakeDue = armed |> List.exists (fun (Instant w) -> w <= now)
                    let beatDue = ownTime && beatMs.IsSome && now >= nextBeat
                    if wakeDue || beatDue then
                        // fire ONE own-time occasion (a Tick). A slept host can leave several wakes past-due at once;
                        // the Tick carries no topic, so they collapse to one rousing (fire-late). The DISARM happens
                        // after that Tick commits (in foldOnce), never here — so a crash before the commit leaves the
                        // wake armed and it simply fires late, never silently dropped. Advance the beat if it was due.
                        if beatDue then nextBeat <- match beatMs with Some b -> now + b | None -> Int64.MaxValue
                        work.Enqueue(AckNone, Tick(env.clock.now ()))
                    else
                        // about to block. If her own time is paused (stalled / no heartbeat), keep the next beat in
                        // the future so clearing a long stall doesn't fire a backlog of catch-up Ticks.
                        if not ownTime || beatMs.IsNone then
                            match beatMs with Some b -> nextBeat <- now + b | None -> ()
                        // wake at the soonest own-time deadline: the next beat or the earliest armed wake.
                        let nextWake = armed |> List.fold (fun acc (Instant w) -> min acc w) Int64.MaxValue
                        let nextBeatEff = if ownTime && beatMs.IsSome then nextBeat else Int64.MaxValue
                        let deadline = min nextBeatEff nextWake
                        use cts = new CancellationTokenSource()
                        if deadline <> Int64.MaxValue then
                            cts.CancelAfter(int (min (max 1L (deadline - now)) (int64 Int32.MaxValue)))
                        try
                            let! more = inbox.WaitToReadAsync(cts.Token).AsTask()
                            if not more then alive <- false
                            else
                                let! m = inbox.ReadAsync().AsTask()
                                work.Enqueue(AckNone, Perceived m)
                        with :? OperationCanceledException -> () // a deadline hit → loop to fire the due Tick
        }
