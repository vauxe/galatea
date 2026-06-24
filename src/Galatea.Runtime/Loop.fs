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
    { inFlight: int       // result-bearing effects in flight (a Think out, plus the awaited tool calls)
      openInvokes: int    // the join: tool invokes still awaited
      watermark: int      // the durable watermark (events committed)
      atRest: bool        // nothing in flight ⟺ at rest
      repeats: int        // consecutive identical replies (the stall count)
      stalled: bool }     // the stall reflex tripped (the reply stopped advancing)

module RuntimeStatus =
    let empty = { inFlight = 0; openInvokes = 0; watermark = 0; atRest = true; repeats = 0; stalled = false }

// The adapters + tunables the loop runs against. The tunables (budget, recentBound, stallAfter, pace) are the
// "settled in code" knobs ARCHITECTURE.md leaves to the shell — none is a conversational ceiling.
type Env =
    { dir: string
      mind: Mind
      memory: Memory
      tools: Tools
      faces: Faces
      clock: Clock
      budget: Budget               // the real attention window assemble trims to
      recentBound: int             // how many recent turns to carry as the volatile tail
      stallAfter: int              // fixed-point repeat threshold (trips only on a non-evolving reply)
      timeout: TimeSpan            // per-port deadline → an honest result (a mind Faulted, or a tool's Answered Refused), never a frozen being-instance
      pace: unit -> Task<unit>     // compute pacing before a Think: slows, never forbids
      constitution: unit -> Block list // the seeded given (the standing frame), read fresh each think — immutable
      standingSelf: unit -> Block list // the reserved, self-authored standing self, furnished unconditionally by name (the current who-I-am)
      report: RuntimeStatus -> unit } // surface the live snapshot for the `status` built-in (no-op if unused)

// The shell's live context beyond the folded State: the recent-tail Turns (rebuilt from disk on recovery). Public so a
// driver can inspect what reached the model's attention.
type Live =
    { state: State
      wm: int
      recent: Turn list              // oldest-first, bounded to recentBound — the volatile short-term tail, projected from the ledger
      stalled: bool }                // the stall reflex tripped → pause self-scheduled own-time (armed wakes) until a perception, so a fixed point that arms an immediate wake can't re-trigger itself

// The shell's interpreter + single-writer loop. `decide` folds an event into State + Effects; the fold is committed;
// the durable outbox is dispatched through the ports; each result-bearing effect's resolution folds back as an event
// (Replied / Answered / Faulted), its outbox entry marked Done only once that event is journaled — so a crash-suspect
// effect is re-run on redrive (at-least-once) and a duplicate resolution is absorbed by `decide`.
module Loop =

    [<Literal>]
    let private nonAdvancing = "non-advancing"
    [<Literal>]
    let private clockWho = "clock"

    // what a folded event's outbox entry needs after its commit, carried through the work queue so the
    // single-writer loop stays the only thing that mutates the store.
    type private Ack =
        | AckNone               // an external input or an own-time clock perception — nothing to settle
        | AckOutbox of string   // a dispatched effect's resolution — mark its entry Done now it's journaled

    let private faultOf (ex: exn) =
        match ex with
        | :? TimeoutException
        | :? OperationCanceledException -> "timeout"
        | _ -> ex.Message

    let private trim n xs =
        let len = List.length xs
        if len <= n then xs else xs |> List.skip (len - n)

    // The ToolRef that issued a CallId, looked up from the recent record (the Call block always precedes its Answered
    // in the ledger, so the attribution is present). Defensive default if the Call was trimmed away.
    let private toolRefOf (cid: CallId) (recent: Turn list) : ToolRef =
        recent
        |> List.collect (fun t -> t.content)
        |> List.tryPick (function Call (c, tr, _) when c = cid -> Some tr | _ -> None)
        |> Option.defaultValue (ToolRef "tool")

    // Project one event into the recent-tail turn(s): a perception is a User turn; a reply an Assistant turn (carrying
    // its reasoning); a tool answer a Tool turn (a Result block, attributed by looking up the Call's ToolRef). A mind
    // fault contributes no turn (the shell surfaces a Notice, never the model's output).
    let private turnsOf (recent: Turn list) (ev: Event) : Turn list =
        match ev with
        | Perceived (s, blocks) -> [ { role = User s; content = blocks; reasoning = None } ]
        | Replied (blocks, reasoning) -> [ { role = Assistant; content = blocks; reasoning = reasoning } ]
        | Answered (cid, outcome) -> [ { role = Tool; content = [ Result(cid, toolRefOf cid recent, outcome) ]; reasoning = None } ]
        | Faulted _ -> []

    // CallIds appearing in an event (the shell's mints), so recovery resumes the counter past the max — a fresh Think's
    // calls never collide with anything still in the recent window.
    let private cidsIn (ev: Event) : int list =
        let fromBlocks bs = bs |> List.choose (function Call (CallId i, _, _) -> Some i | _ -> None)
        match ev with
        | Replied (bs, _) -> fromBlocks bs
        | Perceived (_, bs) -> fromBlocks bs
        | Answered (CallId i, _) -> [ i ]
        | Faulted _ -> []

    // The text the model said this reply (its Text blocks), for the shell to surface.
    let private sayOf (blocks: Block list) : string =
        blocks |> List.choose (function Text t -> Some t | _ -> None) |> String.concat ""

    // The autonomic compress reflex, wired to this being-instance: the char headroom assemble leaves for the recent tail,
    // and a condenser = the rented Mind under the deadline (no answer → mechanical marker, the loop never freezes). The
    // mind call here is autonomic and NEVER journaled — it shapes the view, not the record.
    let private compressRecent (env: Env) (recent: Turn list) : Task<Turn list> =
        // the SAME budget assemble trims the recent tail to (framed givens, labels + separators included) — so a tail
        // compress declares "fits" is never then hard-trimmed by assemble, dropping a turn compress believed it kept.
        let headroom = Assemble.recentBudget env.budget (env.constitution ()) (env.standingSelf ())
        let condense (span: Turn list) : Task<Block list> =
            task {
                try
                    let! reply = (env.mind.think (Compress.condensePrompt span)).WaitAsync env.timeout
                    return (if String.IsNullOrWhiteSpace reply.say then [] else [ Text reply.say ])
                with _ -> return [] // mind unreachable/timeout → mechanical fallback in Compress.apply (still lossless)
            }
        Compress.apply condense headroom recent

    // Dispatch one outbox effect. Both effects are result-bearing and return the event they fold to (NOT marked Done
    // here — the loop does that once it's journaled). A throwing/timing-out port becomes an honest result (mind →
    // Faulted; tool → an attributed Answered Refused), never a hang. The bool is the stall signal. The Think branch is
    // where the shell mints the reply's CallIds (serial — Thinks are dispatched on the ordered path).
    let private dispatchOne (env: Env) (live: Live) (nextId: int ref) (e: OutboxEntry) : Task<Event option * bool> =
        task {
            let setStatus s = Store.updateOutbox env.dir { e with status = s }
            let inline awaited (t: Task<'a>) = t.WaitAsync env.timeout

            match e.effect with
            | Invoke (cid, tool, args) ->
                setStatus Started
                try
                    let! outcome = awaited (env.tools.invoke { tool = tool; args = args })
                    return Some(Answered(cid, outcome)), false
                with ex ->
                    // a tool that gives no answer (timeout / throw) IS the tool refusing — an attributed Answered Refused
                    // (Faulted is reserved for MIND faults, which carry no tool), so its Tool turn stays self-described.
                    return Some(Answered(cid, Refused("no answer — " + faultOf ex))), false
            | Think ->
                if live.state.repeats >= env.stallAfter then
                    setStatus Started // the reflex ran; the loop settles it once its Faulted is journaled
                    do! env.faces.notify NonAdvancing // a fixed point, surfaced honestly — never forbidden, just at rest
                    return Some(Faulted nonAdvancing), true
                else
                    setStatus Held // committed, awaiting the compute budget
                    do! env.pace ()
                    setStatus Started
                    try
                        // Assemble is PURE and awaits no port (the standing frame is read in-memory), so it needs no
                        // deadline — only the mind is a port that can hang, so `awaited` wraps just `mind.think`. A hung
                        // mind surfaces as a Faulted; the being-instance never freezes.
                        let prompt = Assemble.assemble env.budget (env.constitution ()) (env.standingSelf ()) live.recent (env.tools.catalog ())
                        let! reply = awaited (env.mind.think prompt)
                        // form the reply event: text first, then the tool calls — the shell mints a CallId for each
                        // (the one handle the record's Call, the Invoke, and its Answered all share).
                        let blocks =
                            (if reply.say <> "" then [ Text reply.say ] else [])
                            @ (reply.calls |> List.map (fun c -> incr nextId; Call(CallId !nextId, c.tool, c.args)))
                        return Some(Replied(blocks, reply.reasoning)), false
                    with ex ->
                        do! env.faces.notify MindUnreachable // the model is unreachable; the body never speaks for the mind
                        return Some(Faulted(faultOf ex)), false
        }

    // Dispatch the eligible outbox entries (Queued/Held always; Started only on redrive, at-least-once), returning each
    // result-bearing effect's `(id, event)` and whether the stall reflex tripped.
    //
    // A thought's several `Invoke`s are a parallel SET (joined by `awaiting`, which `decide` discharges
    // order-independently), so they dispatch CONCURRENTLY — the tool calls overlap in wall-clock instead of serializing,
    // while the being-instance stays one continuous self: only the slow IO overlaps; State and the ledger are the loop's
    // alone to write, and the results fold back one event at a time. A lone Think keeps the ordered (serial) path, so its
    // CallId minting is race-free. Concurrency is safe at the store: each outbox entry is its own file.
    let private dispatchEligible (env: Env) (live: Live) (nextId: int ref) (includeStarted: bool) : Task<(string * Event) list * bool> =
        task {
            let eligible (e: OutboxEntry) =
                e.status = Queued || e.status = Held || (includeStarted && e.status = Started)

            let results = List<string * Event>()
            let mutable stalled = false
            let invokeTasks = List<string * Task<Event option * bool>>()
            for e in Store.readOutbox env.dir |> List.filter eligible do
                match e.effect with
                | Invoke _ -> invokeTasks.Add(e.id, dispatchOne env live nextId e) // the synchronous `Started` write runs now on the loop thread; only the tool IO tail overlaps, awaited below
                | _ ->
                    let! ev, st = dispatchOne env live nextId e // a lone Think stays serial — its CallId minting is the loop's alone
                    match ev with Some r -> results.Add(e.id, r) | None -> ()
                    if st then stalled <- true
            for (id, t) in invokeTasks do
                let! ev, st = t
                match ev with Some r -> results.Add(id, r) | None -> ()
                if st then stalled <- true
            return List.ofSeq results, stalled
        }

    // Rebuild the live context after a (re)start: the recent tail, projected from the last `recentBound` ledger events.
    // A restart's tail is thin anyway — the dormancy ARCHITECTURE.md names.
    let private rehydrate (env: Env) (state: State) (wm: int) : Live =
        let tail = Store.readLedgerAfter env.dir (max 0 (wm - env.recentBound))
        let recent = (([], tail) ||> List.fold (fun acc r -> acc @ turnsOf acc r.event)) |> trim env.recentBound
        { state = state; wm = wm; recent = recent; stalled = false }

    // The CallId counter's resume point: past the max CallId BOTH in the recent ledger window AND in the still-open join
    // (`state.awaiting`). The awaiting set is restored verbatim from the snapshot and is NOT bounded by recentBound, so a
    // long-outstanding call's id could sit outside the window; including it guarantees a fresh mint never collides with an
    // in-flight call (which would mis-pair its Answered).
    let private nextCallId (env: Env) (state: State) (wm: int) : int =
        let fromWindow = Store.readLedgerAfter env.dir (max 0 (wm - env.recentBound)) |> List.collect (fun r -> cidsIn r.event)
        let fromAwaiting = state.awaiting |> Set.toList |> List.map (fun (CallId i) -> i)
        match fromWindow @ fromAwaiting with [] -> 0 | xs -> List.max xs

    // The compact live snapshot the `status` built-in reads (only what the loop knows; the App adds sessions etc.).
    let private statusOf (live: Live) : RuntimeStatus =
        { inFlight = (if live.state.thinking then 1 else 0) + Set.count live.state.awaiting
          openInvokes = Set.count live.state.awaiting
          watermark = live.wm
          atRest = not live.state.active
          repeats = live.state.repeats
          stalled = live.stalled }

    // Fold one event: decide; commit (a no-op — an absorbed duplicate resolution from at-least-once redrive — is NOT
    // journaled, else replay would append a second copy of a result); settle the acked entry; disarm a now-due wake on a
    // committed clock perception; surface the reply's words once (the stall reflex suppresses a repeat); update the live
    // caches; dispatch the newly-committed effects. Returns the new live and the results to fold next.
    let private foldOnce (env: Env) (live: Live) (nextId: int ref) (ack: Ack) (ev: Event) : Task<Live * (Ack * Event) list> =
        task {
            let state', effs = Decide.decide live.state ev
            // a NO-OP fold is an ABSORBED duplicate resolution (decide returns the state unchanged with no effects) from
            // at-least-once redrive: a Replied/Faulted with no Think out, or an Answered for an already-discharged call.
            // Journaling it would append a second copy to the record; it is still settled (markDone), just not re-written.
            let noop =
                match ev with
                | Replied _ -> not live.state.thinking
                | Answered (id, _) -> not (Set.contains id live.state.awaiting)
                | Faulted _ -> not live.state.thinking
                | Perceived _ -> false
            let ts = let (Instant ms) = env.clock.now () in ms // stamp each committed event (time-ranged recall / point-in-time)
            let wm' = if noop then live.wm else Persistence.commit env.dir live.wm ts ev state' effs
            match ack with
            | AckOutbox id -> Store.markDone env.dir id
            | AckNone -> ()

            // a committed clock perception (own-time fired) discharges any now-due armed wake — disarm AFTER the commit,
            // never before, so a crash in this window leaves the wake armed and it fires LATE on restart (fire-late, never a silent drop).
            match ev with
            | Perceived (Sender who, _) when who = clockWho && not noop ->
                let n = let (Instant ms) = env.clock.now () in ms
                Store.readWakes env.dir |> List.filter (fun (Instant w) -> w <= n) |> List.iter (Store.disarmWake env.dir)
            | _ -> ()

            // surface the reply's words ONCE: a byte-identical sustained repeat is suppressed (the stall reflex then
            // rests the loop) — decide's fixed point makes repeats > 0 on a repeat; speaking is the shell's, not an effect.
            match ev with
            | Replied (blocks, _) when not noop && state'.repeats = 0 ->
                let say = sayOf blocks
                if say <> "" then do! env.faces.express say
            | _ -> ()

            // the recency tail, count-bounded, then autonomically compressed if it outgrew the attention window
            let turns = if noop then [] else turnsOf live.recent ev
            let! recent' = compressRecent env (trim env.recentBound (live.recent @ turns))
            let stalledBase = match ev with Perceived _ -> false | _ -> live.stalled // new world clears a stall

            let live1 = { state = state'; wm = wm'; recent = recent'; stalled = stalledBase }
            let! results, stalledNow = dispatchEligible env live1 nextId false
            Store.pruneCompleted env.dir wm' // the outbox is now redrive-state only, so prune Done entries at-or-below the watermark
            let live' = { live1 with stalled = stalledBase || stalledNow }
            env.report (statusOf live') // surface the live snapshot for the status built-in
            return live', (results |> List.map (fun (id, e) -> AckOutbox id, e))
        }

    // Drive a batch of events to rest (a turn's own cascade drains before the next queued event) — synchronous and
    // deterministic, the testable core. Rehydrates the live context first.
    let drive (env: Env) (state: State) (wm: int) (events: Event list) : Task<Live> =
        let nextId = ref (nextCallId env state wm)
        let rec loop (live: Live) queue =
            task {
                match queue with
                | [] -> return live
                | (ack, ev) :: rest ->
                    let! live', results = foldOnce env live nextId ack ev
                    return! loop live' (results @ rest)
            }
        loop (rehydrate env state wm) (events |> List.map (fun e -> AckNone, e))

    // Redrive a prior run's in-flight outbox (Queued/Held/Started) — at-least-once recovery, exposed for tests.
    let redrive (env: Env) (state: State) (wm: int) : Task<Event list> =
        task {
            let nextId = ref (nextCallId env state wm)
            let! results, _ = dispatchEligible env (rehydrate env state wm) nextId true
            return results |> List.map snd
        }

    // The production single-writer loop. A turn's cascade drains to rest before the next external input is read (the
    // priority discipline, so an input flood can't starve in-flight results). On start it redrives any outbox a previous
    // run left. At rest it blocks for the next input, waking when an armed wake falls due (the loop's self-scheduled
    // own-time — the only spontaneous trigger; there is no imposed heartbeat). Stops on a closed inbox.
    let run (env: Env) (inbox: ChannelReader<Sender * Block list>) (state0: State) (wm0: int) : Task =
        task {
            let work = Queue<Ack * Event>()
            let mutable live = rehydrate env state0 wm0
            let nextId = ref (nextCallId env state0 wm0)
            env.report (statusOf live) // an initial snapshot, before the first fold or idle block
            let mutable alive = true

            let nowMs () = let (Instant n) = env.clock.now () in n

            let! redriven, _ = dispatchEligible env live nextId true
            for (id, ev) in redriven do work.Enqueue(AckOutbox id, ev)

            while alive do
                if work.Count > 0 then
                    let ack, ev = work.Dequeue()
                    let! live', results = foldOnce env live nextId ack ev
                    live <- live'
                    for r in results do work.Enqueue r
                else
                    // at rest — self-scheduled own-time is the armed wakes (no imposed beat). Fire a due one as a clock
                    // perception (an occasion the model answers, the body never naming the topic), else block for the next
                    // input until the earliest armed wake falls due. A fixed-point stall pauses own-time; a perception clears it.
                    let now = nowMs ()
                    let armed = if live.stalled then [] else Store.readWakes env.dir // read once per idle pass (this branch blocks afterwards, so it's not a spin)
                    let dueWake = armed |> List.exists (fun (Instant w) -> w <= now)
                    if dueWake then
                        // fire ONE own-time occasion as a clock perception. A slept host can leave several wakes past-due
                        // at once; the perception carries no topic, so they collapse to one rousing (fire-late). The DISARM
                        // happens after that perception commits (in foldOnce), never here — a crash before the commit leaves
                        // the wake armed and it simply fires late, never silently dropped.
                        work.Enqueue(AckNone, Perceived(Sender clockWho, [ Text "(the time you set has come)" ]))
                    else
                        let nextWake = armed |> List.fold (fun acc (Instant w) -> min acc w) Int64.MaxValue
                        use cts = new CancellationTokenSource()
                        if nextWake <> Int64.MaxValue then
                            cts.CancelAfter(int (min (max 1L (nextWake - now)) (int64 Int32.MaxValue)))
                        try
                            let! more = inbox.WaitToReadAsync(cts.Token).AsTask()
                            if not more then alive <- false
                            else
                                let! (sender, blocks) = inbox.ReadAsync().AsTask()
                                work.Enqueue(AckNone, Perceived(sender, blocks))
                        with :? OperationCanceledException -> () // a wake deadline hit → loop to fire the due clock perception
        }
