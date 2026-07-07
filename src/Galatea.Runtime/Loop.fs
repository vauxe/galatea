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
    { inFlight: int // result-bearing work outstanding (an owed model step, plus the awaited tool calls)
      openToolCalls: int // the join: tool calls still awaited
      watermark: int // the durable watermark (events committed)
      idle: bool } // nothing owed, nothing in flight

module RuntimeStatus =
    let empty =
        { inFlight = 0
          openToolCalls = 0
          watermark = 0
          idle = true }

// The adapters + tunables the loop runs against. The tunables (budget, eventWindow, pace) are the
// "settled in code" knobs ARCHITECTURE.md leaves to the shell — none is a conversational ceiling.
type Env =
    { dir: string
      model: Model
      tools: Tools
      ui: Ui
      clock: Clock
      budget: unit -> Budget // the attention window assemble trims to, read fresh each model call
      eventWindow: int // a span of committed events: spaces the near-overflow signal (>= this many committed
      // events between signals). NOT the tail size — the tail is char-bounded to the budget.
      timeout: TimeSpan // optional hard wall-clock cap on a single model call
      toolTimeout: TimeSpan // the per-tool-call backstop, separate from the model timeout
      externalTool: ToolName -> bool // recovery classification: a crash-suspect (Started) EXTERNAL call resolves to an explicit unknown-outcome refusal instead of re-running (the model decides whether to re-issue); inward tools redrive at-least-once
      pace: unit -> Task<unit> // compute pacing before a model step: slows, never forbids
      constitution: unit -> Part list // the seeded given (the standing frame), read fresh each model call — immutable
      pinned: unit -> Part list // the model-authored pinned memory entries, furnished unconditionally into every frame (the reserved "profile" entry among them, by invariant)
      report: RuntimeStatus -> unit // surface the live snapshot for the `status` built-in (no-op if unused)
      notePromptChars: int -> unit } // report the assembled input's char size after each assemble — the shell pairs it with the provider's returned token count to calibrate the budget toward a contextWindow (no-op if unused)

// The shell's live context beyond the folded State: the recent-tail Messages (rebuilt from disk on recovery). Public so a
// driver can inspect what reached the model's attention.
type Live =
    { state: State
      wm: int
      recent: Message list // oldest-first, CHAR-bounded to the budget — the volatile short-term tail, projected from the ledger
      lastSignal: int // the watermark at the last near-overflow signal — rate-limits it (shell bookkeeping; not journaled, recomputed on restart)
      elided: bool } // older content has ever dropped from the VIEW (boot under-restore, char trim, overflow halving) — once true, stays true, and every assembled view carries a mechanical elision mark (view-only, never journaled)

// The shell's interpreter + single-writer loop. `decide` folds an event into State + tool Commands; the fold is
// committed; the durable outbox (tool effects only) is dispatched through the ports, each resolution folding back as a
// ToolResolved whose outbox entry is marked Done only once that event is journaled. The model step is NOT an outbox
// entry: `Decide.due` re-derives it from the folded state, the loop runs it whenever it holds, and a crash before the
// reply commits simply leaves the step due again. A crash-suspect (Started) inward tool is re-run on redrive
// (at-least-once; a duplicate resolution is absorbed by `decide`); a crash-suspect EXTERNAL call resolves to an
// explicit unknown-outcome refusal instead — the runtime cannot know whether the pre-crash attempt fired, and
// re-running could repeat an irreversible effect the ledger would under-count.
module Loop =

    [<Literal>]
    let private clockWho = "clock"

    [<Literal>]
    let private substrateWho = "substrate"

    // A neutral substrate notice (an Input — the same inbound path a person or the clock uses): the model cannot see
    // the token budget, so the runtime, which can, states the bare fact as the window nears full. It carries ONLY the
    // situation and the runtime mechanics (window filling, the dropped stay recall-able, a reply written now rides
    // the tail) — never a structured form or a checkpoint practice. Not because a notice could compel a reply (it can't
    // — the model is free to ignore it; the default interpreter policy governs the OUTPUT, the runtime never gates the
    // reply), but because a form is behavior-shaping content. A checkpoint form, if an owner wants one, lives in the constitution seed
    // (or the model's profile), not here. § Derived Rules, bounded window.
    let private nearFullNotice =
        "(the attention window is nearly full — the oldest messages will soon drop from the model-visible view. "
        + "They remain in the ledger, reachable by recall. A reply written now stays in the recent tail.)"

    // The mechanical elision mark (view-only, never journaled): once anything has dropped from the visible tail, every
    // assembled view says so — a partial view must never present itself as whole. § Derived Rules, bounded window.
    let private elisionMark: Message =
        { role = User(Sender substrateWho)
          content =
            [ Text
                  "(older messages are elided from this view — the full history remains in the ledger, reachable through recall)" ]
          reasoning = None }

    // what a folded event's outbox entry needs after its commit, carried through the work queue so the
    // single-writer loop stays the only thing that mutates the store.
    type private Ack =
        | AckNone // an input, a wake clock input, or a model-step event — nothing to settle
        | AckOutbox of string // a dispatched tool command's resolution — mark its entry Done now it's journaled

    let private errorTextOf (ex: exn) =
        match ex with
        | :? TimeoutException
        | :? OperationCanceledException -> "timeout"
        | _ -> ex.Message

    // The ToolName that issued a ToolCallId, looked up from the recent tail (its ToolCall precedes its ToolResolved). The ToolResolved
    // folds while the call is still AWAITED, and foldOnce keeps an awaited call's message in the tail past the char budget,
    // so the attribution is present when it is baked into the Tool message. Defensive default if the ToolCall is gone anyway.
    let private toolNameOf (cid: ToolCallId) (recent: Message list) : ToolName =
        recent
        |> List.collect (fun t -> t.content)
        |> List.tryPick (function
            | ToolCall(c, tr, _) when c = cid -> Some tr
            | _ -> None)
        |> Option.defaultValue (ToolName "tool")

    // Project one event into the recent-tail messages.
    let private messagesOf (recent: Message list) (ev: Event) : Message list =
        match ev with
        | Input(s, parts) ->
            [ { role = User s
                content = parts
                reasoning = None } ]
        | Reply(parts, reasoning) ->
            [ { role = Agent
                content = parts
                reasoning = reasoning } ]
        | ToolResolved(cid, outcome) ->
            [ { role = Tool
                content = [ ToolResult(cid, toolNameOf cid recent, outcome) ]
                reasoning = None } ]
        | Mark note ->
            [ { role = User(Sender substrateWho)
                content = [ Text note ]
                reasoning = None } ]
        | ModelError _ -> []

    // The text the model said this reply (its Text parts), for the shell to surface.
    let private textOf (parts: Part list) : string =
        parts
        |> List.choose (function
            | Text t -> Some t
            | _ -> None)
        |> String.concat ""

    // Dispatch one outbox tool command, returning the event it folds to (NOT marked Done here — the loop does that once
    // it's journaled). A throwing/timing-out port becomes an honest result (an attributed ToolResolved Refused), never a hang.
    let private dispatchTool (env: Env) (e: OutboxEntry) : Task<Event> =
        task {
            let (CallTool(cid, tool, args)) = e.command
            Store.updateOutbox env.dir { e with status = Started }

            try
                // A GENEROUS per-tool-call backstop (toolTimeout), separate from the model-call deadline: a tool has its own bounds
                // (run via its configured timeout, mcp via its call timeout, spawn is a child runtime instance), so this only fires
                // for a genuinely hung tool — the runtime never freezes — while a long sub-agent delegation is NOT
                // refused at the (short) model-call timeout.
                let! outcome = (env.tools.call { tool = tool; args = args }).WaitAsync env.toolTimeout
                return ToolResolved(cid, outcome)
            with ex ->
                // a tool that gives no answer (tool-local timeout / throw) IS the tool refusing — an attributed ToolResolved
                // Refused (ModelError is reserved for model-step errors, which carry no tool), so its Tool message remains attributed to the tool.
                return ToolResolved(cid, Refused("no answer — " + errorTextOf ex))
        }

    // The model step. NOT an outbox command: the loop runs this whenever `Decide.due` holds, and a crash before the
    // reply commits simply leaves the step due again (pacing is volatile; the ledger is untouched until the reply folds).
    // The reply's ToolCallIds are derived coordinates: the step is serial and the loop is the single writer, so the
    // reply commits at live.wm + 1 and its k-th call is ToolCallId(wm + 1, k) — nothing is minted or scanned.
    let private callModel (env: Env) (live: Live) : Task<Event> =
        task {
            do! env.pace () // compute pacing: slows scheduled wake model steps, never forbids them
            // Assemble is PURE and awaits no port (read in-memory), so it needs no deadline. Only the model is a port
            // that can hang. The never-freezes guarantee is the adapter's stream-idle backstop: a stalled SSE stream
            // tears the read down → the model step returns ModelError, while a long-but-ACTIVE model call (extended reasoning) is
            // never cut. env.timeout is the OPTIONAL hard wall-clock cap on top (Infinite = none, the default); the
            // token (cancelled at that cap) threads through so a real adapter tears the stream down. WaitAsync mirrors
            // the cap so the await returns even if a model ignores the token. A hung model → ModelError.
            use cts = new CancellationTokenSource()
            cts.CancelAfter env.timeout
            // Close the loop on the provider's context-window limit. The runtime keeps no tokenizer, so its char budget
            // can only APPROXIMATE the limit (blind to image payloads, the tool catalog, char-vs-token density) — an
            // open-loop estimate can overshoot → a ContextWindowExceeded. On that signal the runtime drops the OLDEST
            // messages (by RECENCY — reaching the image / dense messages the char budget can't see) and calls the model again, halving
            // the tail until it fits or only the newest message remains. So a mis-sized window cannot leave the runtime
            // stuck; if even the newest message overflows, an honest ModelError. The dropped messages stay in the ledger (recall
            // reaches them) — lossless underneath, as ever.
            let mutable recent = live.recent // shrunk (oldest-first) on each overflow; an imperative loop (a nested let-rec task is not statically compilable)
            let mutable outcome = None

            while Option.isNone outcome do
                try
                    // mark the view as elided once anything has dropped from it (incl. an overflow halving this call).
                    // The mark is mandatory view metadata, not ordinary recent history, so assemble budgets it as a
                    // prefix instead of letting newest-tail trimming drop it first.
                    let viewPrefix =
                        if live.elided || List.length recent < List.length live.recent then
                            [ elisionMark ]
                        else
                            []

                    let prompt =
                        Assemble.assembleWithRecentPrefix
                            (env.budget ())
                            (env.constitution ())
                            (env.pinned ())
                            viewPrefix
                            recent
                            (env.tools.catalog ())

                    env.notePromptChars (Assemble.inputChars prompt) // pair with the returned token count to calibrate the budget toward a contextWindow

                    let! response = (env.model.respond prompt cts.Token).WaitAsync env.timeout
                    // form the reply event: text first, then the tool calls — each carries its derived coordinate id
                    // (the one handle the ledger's ToolCall, the CallTool, and its ToolResolved all share).
                    let parts =
                        (if response.text <> "" then [ Text response.text ] else [])
                        @ (response.toolCalls
                           |> List.mapi (fun k c -> ToolCall(ToolCallId(live.wm + 1, k), c.tool, c.args)))

                    outcome <- Some(Reply(parts, response.reasoning))
                with
                | ContextWindowExceeded _ when List.length recent > 1 ->
                    recent <- recent |> List.skip (List.length recent / 2) // drop the oldest half, re-call on a smaller tail
                | ex ->
                    do! env.ui.notify ModelUnavailable // unreachable, or even the newest message overflows; the runtime never fabricates model output
                    outcome <- Some(ModelError(errorTextOf ex))

            return Option.get outcome
        }

    // Dispatch the eligible outbox entries (Queued always; Started only on redrive), returning each entry's `(id, event)`.
    //
    // One reply's several `CallTool`s are a parallel SET (joined by `pendingToolCalls`, which `decide` discharges
    // order-independently), so they dispatch CONCURRENTLY — the tool calls overlap in wall-clock instead of serializing,
    // while the runtime instance stays one continuous ledger: only the slow IO overlaps; State and the event ledger are the loop's
    // alone to write, and the results fold back one event at a time. Concurrency is safe at the store: the single-writer
    // loop alone mutates outbox state.
    let private dispatchEligible (env: Env) (includeStarted: bool) : Task<(string * Event) list> =
        task {
            let eligible (e: OutboxEntry) =
                e.status = Queued || (includeStarted && e.status = Started)

            let results = List<string * Event>()
            let toolTasks = List<string * Task<Event>>()

            for e in Store.readOutbox env.dir |> List.filter eligible do
                match e.command with
                | CallTool(cid, tool, _) when e.status = Started && env.externalTool tool ->
                    // A crash-suspect EXTERNAL call (Started is eligible only on redrive) is never re-run: the
                    // runtime cannot know whether the pre-crash attempt fired, and re-executing could repeat an
                    // irreversible effect the ledger would then under-count. The honest resolution states exactly
                    // what is known — outcome unknown — and the model decides whether to re-issue.
                    results.Add(
                        e.id,
                        ToolResolved(cid, Refused "outcome unknown — the process crashed while this call was in flight")
                    )
                | CallTool _ -> toolTasks.Add(e.id, dispatchTool env e) // the synchronous `Started` write runs now on the loop thread; only the tool IO tail overlaps, awaited below

            for (id, t) in toolTasks do
                let! ev = t
                results.Add(id, ev)

            return List.ofSeq results
        }

    // How far BACK to read the ledger when restoring the tail at boot — a necessary bounded-boot-memory floor (reading the
    // whole ledger is O(life)), generous enough that for realistic message sizes it over-reads and the char-trim below sizes
    // the tail precisely to the budget. Only an instance with very many TINY messages would under-restore (the older messages stay in
    // the ledger, recall-reachable, and the tail re-grows forward). The exact resume point — a tail watermark persisted in
    // the snapshot, read forward from — is the deferred "bound from-genesis replay" refinement (then this becomes exact).
    [<Literal>]
    let private bootScan = 8192

    // Rebuild the live context after a (re)start: re-project the recent tail from the ledger and CHAR-bound it to the same
    // budget the loop and assemble use, so a restart restores the whole window (not a fixed message count).
    let private rehydrate (env: Env) (state: State) (wm: int) : Live =
        let recentBudget =
            Assemble.recentBudget (env.budget ()) (env.constitution ()) (env.pinned ()) (env.tools.catalog ())

        let tail = Store.readLedgerAfter env.dir (max 0 (wm - bootScan))
        // build newest-first (prepend the <=1 projected message) so the fold is O(n), not O(n^2) from repeated append; then
        // reverse to oldest-first. toolNameOf scans by ToolCallId, so acc order does not affect the attribution.
        let untrimmed =
            (([], tail) ||> List.fold (fun acc r -> messagesOf acc r.event @ acc))
            |> List.rev

        let recent = Assemble.trimMessages recentBudget untrimmed

        { state = state
          wm = wm
          recent = recent
          lastSignal = wm - env.eventWindow
          elided = wm > bootScan || List.length recent < List.length untrimmed }

    // The compact live snapshot the `status` built-in reads (only what the loop knows; the App adds sessions etc.).
    let private statusOf (live: Live) : RuntimeStatus =
        { inFlight = (if live.state.callOwed then 1 else 0) + Set.count live.state.pendingToolCalls
          openToolCalls = Set.count live.state.pendingToolCalls
          watermark = live.wm
          idle = not live.state.active }

    // Fold one event: decide; commit (a no-op — an absorbed duplicate resolution from at-least-once redrive — is NOT
    // journaled, else replay would append a second copy of a result); settle the acked entry; disarm a now-due wake on a
    // committed clock input; surface the reply's words; update the live
    // caches; dispatch the newly-committed tool commands. Returns the new live and the results to fold next.
    let private foldOnce (env: Env) (live: Live) (ack: Ack) (ev: Event) : Task<Live * (Ack * Event) list> =
        task {
            let state', commands = Decide.decide live.state ev
            // a NO-OP fold is an ABSORBED duplicate resolution (decide returns the state unchanged with no commands):
            // a Reply/ModelError when no model step was due, or a ToolResolved for an already-discharged call
            // (exactly what an at-least-once redrive produces). Journaling it would append a second copy to the
            // ledger; it is still settled (markDone), just not re-written.
            let noop =
                match ev with
                | Reply _
                | ModelError _ -> not (Decide.due live.state)
                | ToolResolved(id, _) -> not (Set.contains id live.state.pendingToolCalls)
                | Input _
                | Mark _ -> false

            let ts = let (Instant ms) = env.clock.now () in ms // stamp each committed event (time-ranged recall / point-in-time)

            let wm' =
                if noop then
                    live.wm
                else
                    Persistence.commit env.dir live.wm ts ev state' commands

            match ack with
            | AckOutbox id -> Store.markDone env.dir id
            | AckNone -> ()

            // a committed clock input from a scheduled wake discharges any now-due armed wake — disarm AFTER the commit,
            // never before, so a crash in this window leaves the wake armed and it fires LATE on restart (fire-late, never a silent drop).
            match ev with
            | Input(Sender who, _) when who = clockWho && not noop ->
                let n = let (Instant ms) = env.clock.now () in ms

                Store.readWakes env.dir
                |> List.filter (fun (Instant w) -> w <= n)
                |> List.iter (Store.disarmWake env.dir)
            | _ -> ()

            // surface the reply's words; speaking is the shell's, not a command.
            match ev with
            | Reply(parts, _) when not noop ->
                let text = textOf parts

                if text <> "" then
                    do! env.ui.display text
            | _ -> ()

            // the recency tail, CHAR-bounded to the same budget assemble trims the prompt to — the model carries the whole
            // window, never an arbitrary message count (a 64-message cap would waste a 1M-token window). Lossless: the dropped
            // oldest messages stay in the ledger, reached by recall. (eventWindow does not bound the tail; it only
            // spaces the near-overflow signal and scopes the ToolCallId-resume scan.)
            let recentBudget =
                Assemble.recentBudget (env.budget ()) (env.constitution ()) (env.pinned ()) (env.tools.catalog ())

            let messages = if noop then [] else messagesOf live.recent ev
            let combined = live.recent @ messages
            let trimmed = Assemble.trimMessages recentBudget combined
            // Keep alive any message whose ToolCall is still pending, even past the char budget, so the later
            // ToolResolved message can be attributed correctly.
            let recent' =
                let awaitsResult (t: Message) =
                    t.content
                    |> List.exists (function
                        | ToolCall(c, _, _) -> Set.contains c state'.pendingToolCalls
                        | _ -> false)

                match
                    combined
                    |> List.filter (fun t -> awaitsResult t && not (List.contains t trimmed))
                with
                | [] -> trimmed
                | held -> held @ trimmed

            // near-overflow: when the tail crosses ~80% of that char budget, the model can still see most of what is about
            // to drop, so hand it a substrate Input noting so — its next reply MAY be a checkpoint that rides the tail
            // (the runtime neither writes nor identifies it; § Derived Rules, bounded window). Rate-limited by WATERMARK DISTANCE: at least
            // eventWindow committed events between signals, so a tool cascade or an input flood — many active folds
            // over a tail that stays full — yields at most one notice per that many events, and the notice's own model step
            // cannot re-trigger it. Best-effort (recomputed, not recovered): a crash before it folds just re-evaluates
            // after restart. (A lone oversized message can overshoot the headroom; the char-trim + recall backstop it.)
            let over =
                not noop
                && state'.active
                && recentBudget > 0
                && Assemble.messagesLength recent' > recentBudget / 5 * 4

            let emitSignal = over && wm' - live.lastSignal >= env.eventWindow
            let lastSignal' = if emitSignal then wm' else live.lastSignal

            let live' =
                { state = state'
                  wm = wm'
                  recent = recent'
                  lastSignal = lastSignal'
                  elided = live.elided || List.length trimmed < List.length combined }

            let! results = dispatchEligible env false
            Store.pruneCompleted env.dir wm' // the outbox is now redrive-state only, so prune Done entries at-or-below the watermark
            env.report (statusOf live') // surface the live snapshot for the status built-in

            let extra =
                if emitSignal then
                    [ AckNone, Input(Sender substrateWho, [ Text nearFullNotice ]) ]
                else
                    []

            return live', (results |> List.map (fun (id, e) -> AckOutbox id, e)) @ extra
        }

    // Drive a batch of events to rest (a message's own cascade — its due model steps included — drains before the next
    // queued event, the same priority discipline `run` keeps) — synchronous and deterministic, the testable core.
    // Rehydrates the live context first.
    let drive (env: Env) (state: State) (wm: int) (events: Event list) : Task<Live> =
        let rec loop (live: Live) (cascade: (Ack * Event) list) (upcoming: Event list) =
            task {
                match cascade with
                | (ack, ev) :: rest ->
                    let! live', results = foldOnce env live ack ev
                    return! loop live' (results @ rest) upcoming
                | [] when Decide.due live.state ->
                    let! ev = callModel env live
                    return! loop live [ AckNone, ev ] upcoming
                | [] ->
                    match upcoming with
                    | e :: more -> return! loop live [ AckNone, e ] more
                    | [] -> return live
            }

        loop (rehydrate env state wm) [] events

    // Redrive a prior run's in-flight outbox (Queued/Started) — recovery, exposed for tests. Inward tools re-run
    // at-least-once; a crash-suspect external call resolves to an unknown-outcome refusal. The model step is not
    // redriven at all: `Decide.due` re-derives it from the recovered state.
    let redrive (env: Env) (_state: State) (_wm: int) : Task<Event list> =
        task {
            let! results = dispatchEligible env true
            return results |> List.map snd
        }

    // The production single-writer loop. A message's cascade drains to rest before the next external input is read (the
    // priority discipline, so an input flood can't starve in-flight results). On start it redrives any outbox a previous
    // run left, and an owed model step re-derives from the recovered state. At rest it parts for the next input, waking
    // when an armed wake falls due. A scheduled wake is the only spontaneous trigger; there is no imposed heartbeat.
    // Stops on a closed inbox.
    let run (env: Env) (inbox: ChannelReader<Sender * Part list>) (state0: State) (wm0: int) : Task =
        task {
            let work = Queue<Ack * Event>()
            let mutable live = rehydrate env state0 wm0
            env.report (statusOf live) // an initial snapshot, before the first fold or idle block
            let mutable alive = true

            let nowMs () = let (Instant n) = env.clock.now () in n

            let! redriven = dispatchEligible env true

            for (id, ev) in redriven do
                work.Enqueue(AckOutbox id, ev)

            while alive do
                if work.Count > 0 then
                    let ack, ev = work.Dequeue()
                    let! live', results = foldOnce env live ack ev
                    live <- live'

                    for r in results do
                        work.Enqueue r
                elif Decide.due live.state then
                    // the owed model step falls due (an input folded, or the join emptied) — run it and fold its reply.
                    let! ev = callModel env live
                    work.Enqueue(AckNone, ev)
                else
                    // at rest — scheduled wakes are armed wakes (no imposed beat). Fire a due one as a clock
                    // input (an occasion the model answers, the runtime never naming the topic), else block for the next
                    // input until the earliest armed wake falls due.
                    let now = nowMs ()
                    let armed = Store.readWakes env.dir // read once per idle pass (this branch parts afterwards, so it's not a spin)
                    let dueWake = armed |> List.exists (fun (Instant w) -> w <= now)

                    if dueWake then
                        // fire ONE scheduled wake as a clock input. A slept host can leave several wakes past-due
                        // at once; the input carries no topic, so they collapse to one wake signal (fire-late). The DISARM
                        // happens after that input commits (in foldOnce), never here — a crash before the commit leaves
                        // the wake armed and it simply fires late, never silently dropped.
                        work.Enqueue(AckNone, Input(Sender clockWho, [ Text "(a scheduled wake is due)" ]))
                    else
                        let nextWake = armed |> List.fold (fun acc (Instant w) -> min acc w) Int64.MaxValue
                        use cts = new CancellationTokenSource()

                        if nextWake <> Int64.MaxValue then
                            cts.CancelAfter(int (min (max 1L (nextWake - now)) (int64 Int32.MaxValue)))

                        try
                            let! more = inbox.WaitToReadAsync(cts.Token).AsTask()

                            if not more then
                                alive <- false
                            else
                                let! (sender, parts) = inbox.ReadAsync().AsTask()
                                work.Enqueue(AckNone, Input(sender, parts))
                        with :? OperationCanceledException ->
                            () // a wake deadline hit → loop to fire the due clock input
        }
