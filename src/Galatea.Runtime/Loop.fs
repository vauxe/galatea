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
      atRest: bool }      // nothing in flight ⟺ at rest

module RuntimeStatus =
    let empty = { inFlight = 0; openInvokes = 0; watermark = 0; atRest = true }

// The adapters + tunables the loop runs against. The tunables (budget, recentBound, pace) are the
// "settled in code" knobs ARCHITECTURE.md leaves to the shell — none is a conversational ceiling.
type Env =
    { dir: string
      mind: Mind
      memory: Memory
      tools: Tools
      faces: Faces
      clock: Clock
      budget: unit -> Budget       // the attention window assemble trims to, read FRESH each think — when a contextWindow is provisioned the shell calibrates it toward that token target from the provider's returned usage (cc-style), so it adapts per think; otherwise a constant
      recentBound: int             // NOT the tail size (the tail is char-bounded to the budget): the near-overflow signal's
                                   // spacing (>= this many committed events between signals) and the callId-resume scan window
      timeout: TimeSpan            // OPTIONAL hard wall-clock cap on a single think (Timeout.InfiniteTimeSpan = none, the default — no ceiling). The always-on never-freezes backstop is the adapter's stream-idle timeout (a stalled mind faults); a deployment sets a finite value here only to bound cost/latency
      toolTimeout: TimeSpan        // the per-INVOKE backstop, SEPARATE + generous: tools have their own bounds (run via its grant, mcp via its call timeout, spawn is a child runtime instance), so this only catches a genuinely HUNG tool — binding a tool to the think deadline would wrongly fault a long sub-agent (a claude / codex delegation) mid-work
      pace: unit -> Task<unit>     // compute pacing before a Think: slows, never forbids
      constitution: unit -> Block list // the seeded given (the standing frame), read fresh each think — immutable
      profile: unit -> Block list // the reserved, model-authored profile, furnished unconditionally by name (the current profile entry)
      report: RuntimeStatus -> unit // surface the live snapshot for the `status` built-in (no-op if unused)
      notePromptChars: int -> unit } // report the assembled input's char size after each assemble — the shell pairs it with the provider's returned token count to calibrate the budget toward a contextWindow (no-op if unused)

// The shell's live context beyond the folded State: the recent-tail Turns (rebuilt from disk on recovery). Public so a
// driver can inspect what reached the model's attention.
type Live =
    { state: State
      wm: int
      recent: Turn list              // oldest-first, CHAR-bounded to the budget — the volatile short-term tail, projected from the ledger
      lastSignal: int }              // the watermark at the last near-overflow signal — rate-limits it (shell bookkeeping; not journaled, recomputed on restart)

// The shell's interpreter + single-writer loop. `decide` folds an event into State + Effects; the fold is committed;
// the durable outbox is dispatched through the ports; each result-bearing effect's resolution folds back as an event
// (Replied / Answered / Faulted), its outbox entry marked Done only once that event is journaled — so a crash-suspect
// effect is re-run on redrive (at-least-once) and a duplicate resolution is absorbed by `decide`.
module Loop =

    [<Literal>]
    let private clockWho = "clock"

    [<Literal>]
    let private substrateWho = "substrate"

    // A neutral substrate notice (a Perceived — the same inbound path a person or the clock uses): the model cannot see
    // the token budget, so the runtime, which can, states the bare fact as the window nears full. It carries ONLY the
    // situation and the runtime mechanics (window filling, the dropped stay recall-able, a reply written now rides
    // the tail) — never a structured form or a checkpoint practice. Not because a notice could compel a reply (it can't
    // — the model is free to ignore it; the default interpreter policy governs the OUTPUT, the runtime never gates the
    // reply), but because a form is behavior-shaping content. A checkpoint form, if an owner wants one, lives in the constitution seed
    // (or the model's profile), not here. § The window.
    let private nearFullNotice =
        "(the attention window is nearly full — the oldest turns will soon drop from the model-visible view. "
        + "They remain in the record, reachable by recall. A reply written now stays in the recent tail.)"

    // what a folded event's outbox entry needs after its commit, carried through the work queue so the
    // single-writer loop stays the only thing that mutates the store.
    type private Ack =
        | AckNone               // an external input or a scheduled wake clock perception — nothing to settle
        | AckOutbox of string   // a dispatched effect's resolution — mark its entry Done now it's journaled

    let private faultOf (ex: exn) =
        match ex with
        | :? TimeoutException
        | :? OperationCanceledException -> "timeout"
        | _ -> ex.Message

    // The ToolRef that issued a CallId, looked up from the recent tail (its Call precedes its Answered). The Answered
    // folds while the call is still AWAITED, and foldOnce keeps an awaited call's turn in the tail past the char budget,
    // so the attribution is present when it is baked into the Tool turn. Defensive default if the Call is gone anyway.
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

    // Dispatch one outbox effect. Both effects are result-bearing and return the event they fold to (NOT marked Done
    // here — the loop does that once it's journaled). A throwing/timing-out port becomes an honest result (mind →
    // Faulted; tool → an attributed Answered Refused), never a hang. The Think branch is where the shell mints the
    // reply's CallIds (serial — Thinks are dispatched on the ordered path).
    let private dispatchOne (env: Env) (live: Live) (nextId: int ref) (e: OutboxEntry) : Task<Event option> =
        task {
            let setStatus s = Store.updateOutbox env.dir { e with status = s }

            match e.effect with
            | Invoke (cid, tool, args) ->
                setStatus Started
                try
                    // A GENEROUS per-invoke backstop (toolTimeout), separate from the think deadline: a tool has its own bounds
                    // (run via its grant timeout, mcp via its call timeout, spawn is a child runtime instance), so this only fires
                    // for a genuinely hung tool — the runtime never freezes — while a long sub-agent delegation is NOT
                    // faulted at the (short) think timeout.
                    let! outcome = (env.tools.invoke { tool = tool; args = args }).WaitAsync env.toolTimeout
                    return Some(Answered(cid, outcome))
                with ex ->
                    // a tool that gives no answer (tool-local timeout / throw) IS the tool refusing — an attributed Answered
                    // Refused (Faulted is reserved for model-call faults, which carry no tool), so its Tool turn remains attributed to the tool.
                    return Some(Answered(cid, Refused("no answer — " + faultOf ex)))
            | Think ->
                setStatus Held // committed, awaiting the compute budget
                do! env.pace ()
                setStatus Started
                // Assemble is PURE and awaits no port (read in-memory), so it needs no deadline. Only the mind is a port
                // that can hang. The never-freezes guarantee is the adapter's stream-idle backstop: a stalled SSE stream
                // tears the read down → the think faults → Faulted, while a long-but-ACTIVE think (extended reasoning) is
                // never cut. env.timeout is the OPTIONAL hard wall-clock cap on top (Infinite = none, the default); the
                // token (cancelled at that cap) threads through so a real adapter tears the stream down. WaitAsync mirrors
                // the cap so the await returns even if a mind ignores the token. A hung mind → Faulted.
                use cts = new CancellationTokenSource()
                cts.CancelAfter env.timeout
                // Close the loop on the provider's context-window limit. The runtime keeps no tokenizer, so its char budget
                // can only APPROXIMATE the limit (blind to image payloads, the tool catalog, char-vs-token density) — an
                // open-loop estimate can overshoot → a ContextWindowExceeded. On that signal the runtime drops the OLDEST
                // turns (by RECENCY — reaching the image / dense turns the char budget can't see) and re-thinks, halving
                // the tail until it fits or only the newest turn remains. So a mis-sized window cannot leave the runtime
                // stuck; if even the newest turn overflows, an honest Faulted. The dropped turns stay in the ledger (recall
                // reaches them) — lossless underneath, as ever.
                let mutable recent = live.recent // shrunk (oldest-first) on each overflow; an imperative loop (a nested let-rec task is not statically compilable)
                let mutable outcome = None
                while Option.isNone outcome do
                    try
                        let prompt = Assemble.assemble (env.budget ()) (env.constitution ()) (env.profile ()) recent (env.tools.catalog ())
                        env.notePromptChars (Assemble.inputChars prompt) // pair with the returned token count to calibrate the budget toward a contextWindow

                        let! reply = (env.mind.think prompt cts.Token).WaitAsync env.timeout
                        // form the reply event: text first, then the tool calls — the shell mints a CallId for each
                        // (the one handle the record's Call, the Invoke, and its Answered all share).
                        let blocks =
                            (if reply.say <> "" then [ Text reply.say ] else [])
                            @ (reply.calls |> List.map (fun c -> incr nextId; Call(CallId !nextId, c.tool, c.args)))
                        outcome <- Some(Replied(blocks, reply.reasoning))
                    with
                    | ContextWindowExceeded _ when List.length recent > 1 ->
                        recent <- recent |> List.skip (List.length recent / 2) // drop the oldest half, re-think on a smaller tail
                    | ex ->
                        do! env.faces.notify MindUnreachable // unreachable, or even the newest turn overflows; the runtime never fabricates model output
                        outcome <- Some(Faulted(faultOf ex))
                return outcome
        }

    // Dispatch the eligible outbox entries (Queued/Held always; Started only on redrive, at-least-once), returning each
    // result-bearing effect's `(id, event)`.
    //
    // A thought's several `Invoke`s are a parallel SET (joined by `awaiting`, which `decide` discharges
    // order-independently), so they dispatch CONCURRENTLY — the tool calls overlap in wall-clock instead of serializing,
    // while the runtime instance stays one continuous record: only the slow IO overlaps; State and the event record are the loop's
    // alone to write, and the results fold back one event at a time. A lone Think keeps the ordered (serial) path, so its
    // CallId minting is race-free. Concurrency is safe at the store: the single-writer loop alone mutates outbox state.
    let private dispatchEligible (env: Env) (live: Live) (nextId: int ref) (includeStarted: bool) : Task<(string * Event) list> =
        task {
            let eligible (e: OutboxEntry) =
                e.status = Queued || e.status = Held || (includeStarted && e.status = Started)

            let results = List<string * Event>()
            let invokeTasks = List<string * Task<Event option>>()
            for e in Store.readOutbox env.dir |> List.filter eligible do
                match e.effect with
                | Invoke _ -> invokeTasks.Add(e.id, dispatchOne env live nextId e) // the synchronous `Started` write runs now on the loop thread; only the tool IO tail overlaps, awaited below
                | _ ->
                    let! ev = dispatchOne env live nextId e // a lone Think stays serial — its CallId minting is the loop's alone
                    match ev with Some r -> results.Add(e.id, r) | None -> ()
            for (id, t) in invokeTasks do
                let! ev = t
                match ev with Some r -> results.Add(id, r) | None -> ()
            return List.ofSeq results
        }

    // How far BACK to read the ledger when restoring the tail at boot — a necessary bounded-boot-memory floor (reading the
    // whole ledger is O(life)), generous enough that for realistic turn sizes it over-reads and the char-trim below sizes
    // the tail precisely to the budget. Only an instance with very many TINY turns would under-restore (the older turns stay in
    // the ledger, recall-reachable, and the tail re-grows forward). The exact resume point — a tail watermark persisted in
    // the snapshot, read forward from — is the deferred "bound from-genesis replay" refinement (then this becomes exact).
    [<Literal>]
    let private bootScan = 8192

    // Rebuild the live context after a (re)start: re-project the recent tail from the ledger and CHAR-bound it to the same
    // budget the loop and assemble use, so a restart restores the whole window (not a fixed turn count).
    let private rehydrate (env: Env) (state: State) (wm: int) : Live =
        let recentBudget = Assemble.recentBudget (env.budget ()) (env.constitution ()) (env.profile ())
        let tail = Store.readLedgerAfter env.dir (max 0 (wm - bootScan))
        // build newest-first (prepend the <=1 projected turn) so the fold is O(n), not O(n^2) from repeated append; then
        // reverse to oldest-first. toolRefOf scans by CallId, so acc order does not affect the attribution.
        let recent = (([], tail) ||> List.fold (fun acc r -> turnsOf acc r.event @ acc)) |> List.rev |> Assemble.trimTurns recentBudget
        { state = state; wm = wm; recent = recent; lastSignal = wm - env.recentBound }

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
          atRest = not live.state.active }

    // Fold one event: decide; commit (a no-op — an absorbed duplicate resolution from at-least-once redrive — is NOT
    // journaled, else replay would append a second copy of a result); settle the acked entry; disarm a now-due wake on a
    // committed clock perception; surface the reply's words; update the live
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

            // a committed clock perception from a scheduled wake discharges any now-due armed wake — disarm AFTER the commit,
            // never before, so a crash in this window leaves the wake armed and it fires LATE on restart (fire-late, never a silent drop).
            match ev with
            | Perceived (Sender who, _) when who = clockWho && not noop ->
                let n = let (Instant ms) = env.clock.now () in ms
                Store.readWakes env.dir |> List.filter (fun (Instant w) -> w <= n) |> List.iter (Store.disarmWake env.dir)
            | _ -> ()

            // surface the reply's words; speaking is the shell's, not an effect.
            match ev with
            | Replied (blocks, _) when not noop ->
                let say = sayOf blocks
                if say <> "" then do! env.faces.express say
            | _ -> ()

            // the recency tail, CHAR-bounded to the same budget assemble trims the prompt to — the model carries the whole
            // window, never an arbitrary turn count (a 64-turn cap would waste a 1M-token window). Lossless: the dropped
            // oldest turns stay in the ledger, reached by recall. (recentBound no longer bounds the tail; it now only
            // spaces the near-overflow signal and scopes the callId-resume scan.)
            let recentBudget = Assemble.recentBudget (env.budget ()) (env.constitution ()) (env.profile ())
            let turns = if noop then [] else turnsOf live.recent ev
            let combined = live.recent @ turns
            let trimmed = Assemble.trimTurns recentBudget combined
            // Keep alive any turn whose Call is still AWAITED, even past the char budget: its Answered folds in a later
            // step while the call is outstanding, and the tool attribution (toolRefOf, baked into the Tool turn then) must
            // find the Call. Once every call in a turn is answered it trims normally. These are few (only in-flight calls);
            // a protected turn is older than the kept suffix, so it leads (the order stays oldest-first).
            let recent' =
                let awaitsResult (t: Turn) = t.content |> List.exists (function Call (c, _, _) -> Set.contains c state'.awaiting | _ -> false)
                match combined |> List.filter (fun t -> awaitsResult t && not (List.contains t trimmed)) with
                | [] -> trimmed
                | held -> held @ trimmed

            // near-overflow: when the tail crosses ~80% of that char budget, the model can still see most of what is about
            // to drop, so hand it a substrate Perceived noting so — its next reply MAY be a checkpoint that rides the tail
            // (the runtime neither writes nor identifies it; § The window). Rate-limited by WATERMARK DISTANCE: at least
            // recentBound committed events between signals, so a tool cascade or a perception flood — many active folds
            // over a tail that stays full — yields at most one notice per that many events, and the notice's own think
            // cannot re-trigger it. Best-effort (recomputed, not recovered): a crash before it folds just re-evaluates
            // after restart. (A lone oversized turn can overshoot the headroom; the char-trim + recall backstop it.)
            let over = not noop && state'.active && recentBudget > 0 && Assemble.turnsLength recent' > recentBudget / 5 * 4
            let emitSignal = over && wm' - live.lastSignal >= env.recentBound
            let lastSignal' = if emitSignal then wm' else live.lastSignal

            let live' = { state = state'; wm = wm'; recent = recent'; lastSignal = lastSignal' }
            let! results = dispatchEligible env live' nextId false
            Store.pruneCompleted env.dir wm' // the outbox is now redrive-state only, so prune Done entries at-or-below the watermark
            env.report (statusOf live') // surface the live snapshot for the status built-in
            let extra = if emitSignal then [ AckNone, Perceived(Sender substrateWho, [ Text nearFullNotice ]) ] else []
            return live', (results |> List.map (fun (id, e) -> AckOutbox id, e)) @ extra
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
            let! results = dispatchEligible env (rehydrate env state wm) nextId true
            return results |> List.map snd
        }

    // The production single-writer loop. A turn's cascade drains to rest before the next external input is read (the
    // priority discipline, so an input flood can't starve in-flight results). On start it redrives any outbox a previous
    // run left. At rest it blocks for the next input, waking when an armed wake falls due. A scheduled wake is the only
    // spontaneous trigger; there is no imposed heartbeat. Stops on a closed inbox.
    let run (env: Env) (inbox: ChannelReader<Sender * Block list>) (state0: State) (wm0: int) : Task =
        task {
            let work = Queue<Ack * Event>()
            let mutable live = rehydrate env state0 wm0
            let nextId = ref (nextCallId env state0 wm0)
            env.report (statusOf live) // an initial snapshot, before the first fold or idle block
            let mutable alive = true

            let nowMs () = let (Instant n) = env.clock.now () in n

            let! redriven = dispatchEligible env live nextId true
            for (id, ev) in redriven do work.Enqueue(AckOutbox id, ev)

            while alive do
                if work.Count > 0 then
                    let ack, ev = work.Dequeue()
                    let! live', results = foldOnce env live nextId ack ev
                    live <- live'
                    for r in results do work.Enqueue r
                else
                    // at rest — scheduled wakes are armed wakes (no imposed beat). Fire a due one as a clock
                    // perception (an occasion the model answers, the runtime never naming the topic), else block for the next
                    // input until the earliest armed wake falls due.
                    let now = nowMs ()
                    let armed = Store.readWakes env.dir // read once per idle pass (this branch blocks afterwards, so it's not a spin)
                    let dueWake = armed |> List.exists (fun (Instant w) -> w <= now)
                    if dueWake then
                        // fire ONE scheduled wake as a clock perception. A slept host can leave several wakes past-due
                        // at once; the perception carries no topic, so they collapse to one wake signal (fire-late). The DISARM
                        // happens after that perception commits (in foldOnce), never here — a crash before the commit leaves
                        // the wake armed and it simply fires late, never silently dropped.
                        work.Enqueue(AckNone, Perceived(Sender clockWho, [ Text "(a scheduled wake is due)" ]))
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
