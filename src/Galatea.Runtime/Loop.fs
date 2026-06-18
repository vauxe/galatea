namespace Galatea.Runtime

open System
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
      /// Deadline for a result-bearing port. A stall surfaces as `Faulted Timeout` so the single-writer
      /// being never freezes on a hung adapter. (True in-port cancellation — threading a CancellationToken
      /// into the adapters — is an adapter-boundary refinement; this deadline keeps the loop live regardless.)
      timeout: System.TimeSpan }

/// The shell's interpreter + single-writer loop. `decide` folds an event into `State` + `Effect`s; the
/// fold is committed (Persistence); then the durable outbox is dispatched through the ports, and each
/// result-bearing effect's resolution folds back as a `Replied` event — appended to the ledger by *that
/// fold*, with the originating outbox entry marked Done only then. So nothing is lost across a crash:
/// a `Started`-but-not-journaled effect is re-run on redrive (at-least-once), and a duplicate `Replied`
/// for an already-resolved `Req` is absorbed by `decide` (inv 9).
module Loop =

    let private faultOf (ex: exn) =
        match ex with
        | :? TimeoutException
        | :? OperationCanceledException -> Timeout
        | _ -> Errored ex.Message

    /// Dispatch one outbox effect through its port. Result-bearing effects (Think/Recall/Invoke) are
    /// marked `Started` before the await (suspect on redrive) and return the `Replied` they resolve to —
    /// they are NOT marked Done here; the loop marks Done once that `Replied` is journaled. A port that
    /// throws resolves to `Faulted` (never a hang, never a dropped `Req`). Fire-and-forget effects
    /// (Express/Cease) run and are marked Done immediately (no `Replied` to journal).
    let private dispatchOne (env: Env) (e: OutboxEntry) : Task<Event option> =
        task {
            let setStatus s = Store.updateOutbox env.dir { e with status = s; attempts = e.attempts + 1 }
            // bound every result-bearing port by the deadline — a stall raises TimeoutException → Faulted Timeout
            let inline awaited (t: Task<'a>) = t.WaitAsync(env.timeout)

            match e.effect with
            | Express expr ->
                do! env.faces.express expr
                setStatus Done
                return None
            | Cease _ ->
                setStatus Done // the loop halts on a Cease; sealing is the cessation slice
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

    /// Fold one event: commit it; if it is a dispatched result, mark its outbox entry Done now that the
    /// `Replied` is journaled; GC completed entries below the watermark; dispatch newly-committed effects.
    /// Returns the new state/watermark, the `(id, Replied)` results to feed back, and whether a Cease sealed.
    let private foldOnce (env: Env) (state: State) (wm: int) (idOpt: string option) (ev: Event) =
        task {
            let state', effs = Decide.decide state ev
            let! wm' = Persistence.commit env.dir env.memory env.clock wm ev state' effs
            match idOpt with
            | Some id -> Store.markDone env.dir id // the dispatched effect's Replied is now in the ledger
            | None -> ()
            let! results = dispatchPending env false
            Store.pruneCompleted env.dir wm' // bound the outbox: drop Done entries below the watermark
            let ceased = effs |> List.exists (function Cease _ -> true | _ -> false)
            return state', wm', (results |> List.map (fun (id, e) -> Some id, e)), ceased
        }

    /// Drive a batch of external events to rest (results fed back ahead of remaining inputs), synchronous
    /// and deterministic — the testable core of the loop. Halts if a `Cease` is committed (sealed being).
    let drive (env: Env) (state: State) (watermark: int) (events: Event list) : Task<State * int> =
        let rec loop state wm queue =
            task {
                match queue with
                | [] -> return state, wm
                | (idOpt, ev) :: rest ->
                    let! state', wm', results, ceased = foldOnce env state wm idOpt ev
                    if ceased then return state', wm'
                    else return! loop state' wm' (results @ rest)
            }

        loop state watermark (events |> List.map (fun e -> None, e))

    /// The production single-writer loop. A turn's own cascade (the `Replied` results) is drained to rest
    /// *before* the next external input is read, so an input flood can't starve the results the loop is
    /// folding — that is the priority discipline, realized as a work queue rather than a second channel.
    /// On start it redrives any outbox left by a previous run (at-least-once). Stops on a committed `Cease`
    /// or a closed inbox.
    /// (Effects dispatch inline within the fold — one turn at a time, correct for a single being. Bounded-
    /// concurrent dispatch with overlapping turns is a later refinement; the `timeout` keeps a slow port
    /// from blocking the loop indefinitely meanwhile.)
    let run (env: Env) (inbox: ChannelReader<Input>) (state0: State) (watermark0: int) : Task =
        task {
            let work = Queue<string option * Event>()
            let mutable state = state0
            let mutable wm = watermark0
            let mutable alive = true

            // redrive a prior run's in-flight effects (Pending + crash-suspect Started) before new input
            let! redriven = dispatchPending env true
            for (id, ev) in redriven do work.Enqueue(Some id, ev)

            while alive do
                if work.Count > 0 then
                    let idOpt, ev = work.Dequeue()
                    let! state', wm', results, ceased = foldOnce env state wm idOpt ev
                    state <- state'
                    wm <- wm'
                    for r in results do work.Enqueue r
                    if ceased then alive <- false
                else
                    // at rest — block for the next external input; a closed inbox is a clean shutdown
                    let! more = inbox.WaitToReadAsync().AsTask()
                    if not more then
                        alive <- false
                    else
                        let! input = inbox.ReadAsync().AsTask()
                        work.Enqueue(None, Arrived input)
        }
