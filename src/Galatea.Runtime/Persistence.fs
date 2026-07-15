namespace Galatea.Runtime

open Galatea.Core

module Persistence =

    [<RequireQualifiedAccess>]
    type RecoveredBlock =
        | Ready
        | ModelPaused
        | EffectBlocked of EffectAttempt

    type internal RecoveryPlan =
        { state: State
          block: RecoveredBlock
          pendingDeliveries: PendingDelivery list }

    // A class with no public constructor is deliberately used instead of a private F# union case. The generic F# JSON
    // converter can reflectively reconstruct private union/record representations, which would turn this validation
    // capability back into caller-controlled data.
    [<Sealed>]
    type ValidatedRecovery private (storeIdentity: System.Guid, plan: RecoveryPlan) =
        member _.state = plan.state
        member _.block = plan.block

        member internal _.StoreIdentity = storeIdentity
        member internal _.Plan = plan

        static member internal Create(storeIdentity, plan) = ValidatedRecovery(storeIdentity, plan)

    let internal requireStore dir (recovery: ValidatedRecovery) =
        let expectedIdentity = recovery.StoreIdentity
        let actualIdentity = Store.storeIdentity dir

        if expectedIdentity <> actualIdentity then
            invalidOp (sprintf "validated recovery belongs to store '%O', not '%O'" expectedIdentity actualIdentity)

        recovery.Plan

    let private nextSequence (SemanticSeq value) =
        SemanticSeq(Store.nextSequenceValue value)

    let private semanticCursor dir =
        let mutable watermark = SemanticSeq 0L
        let mutable buffered: SemanticRecord list = []

        let rec next () =
            match buffered with
            | record :: rest ->
                buffered <- rest
                watermark <- record.sequence
                Some record
            | [] ->
                buffered <- Store.readSemanticPageAfter dir watermark 256

                match buffered with
                | [] -> None
                | _ -> next ()

        next

    let private modelAttemptCursor dir =
        let mutable after: SemanticSeq option = None
        let mutable buffered: ModelAttempt list = []

        let rec next () =
            match buffered with
            | attempt :: rest ->
                buffered <- rest
                after <- Some attempt.basedOn
                Some attempt
            | [] ->
                buffered <- Store.readModelAttemptsPageAfter dir after 256

                match buffered with
                | [] -> None
                | _ -> next ()

        next

    let private validateFrontier (state: State) (attempt: ModelAttempt option) (record: SemanticRecord option) =
        attempt
        |> Option.iter (fun value ->
            if not (Decide.due state) then
                invalidOp (sprintf "model attempt %s does not reference a due semantic frontier" value.id))

        match attempt, record with
        | Some { progress = ModelAttemptProgress.Accepted replySequence }, Some { sequence = sequence; event = Reply _ } when
            replySequence = sequence && sequence = nextSequence state.head
            ->
            ()
        | Some { progress = ModelAttemptProgress.Accepted _ } as accepted, _ ->
            invalidOp (sprintf "accepted model attempt %s does not bind the next semantic reply" accepted.Value.id)
        | Some { progress = ModelAttemptProgress.Open } as openAttempt, Some _ ->
            invalidOp (sprintf "open model attempt %s was bypassed by semantic history" openAttempt.Value.id)
        | Some { progress = ModelAttemptProgress.Failed _ }, Some { event = Input _ }
        | Some { progress = ModelAttemptProgress.Interrupted _ }, Some { event = Input _ } -> ()
        | Some { progress = ModelAttemptProgress.Open }, None
        | Some { progress = ModelAttemptProgress.Failed _ }, None
        | Some { progress = ModelAttemptProgress.Interrupted _ }, None -> ()
        | Some attempt, Some _ ->
            invalidOp (sprintf "model attempt %s was bypassed without an explicit input continuation" attempt.id)
        | None, Some { event = Reply _ } -> invalidOp "semantic reply has no unique accepted model attempt"
        | None, _ -> ()

    let private validateBlockingEffects state (attempts: EffectAttempt list) =
        match attempts with
        | [] -> None
        | [ ({ progress = EffectAttemptProgress.Barrier _ } as attempt) ] -> Some attempt
        | [ ({ progress = EffectAttemptProgress.Open } as attempt) ] ->
            match state.phase with
            | ToolsDue(pending, _) when
                attempt.callId = pending.id
                && attempt.contract = pending.contract
                && attempt.args = pending.args
                ->
                Some attempt
            | _ -> invalidOp (sprintf "open effect attempt %A has no matching pending semantic call" attempt.callId)
        | [ attempt ] -> invalidOp (sprintf "closed effect attempt %A was returned as blocking" attempt.callId)
        | blocking -> invalidOp (sprintf "serial runtime found %d open effect attempts" blocking.Length)

    // Recovery folds the one authoritative semantic history, proves every operational record that can drive recovery,
    // and only then repairs the rebuildable snapshot. Unknown snapshot read failures propagate instead of being
    // mistaken for projection drift.
    let recover dir =
        let facts = Store.readRecoveryFacts dir
        let nextSemantic = semanticCursor dir
        let nextAttempt = modelAttemptCursor dir
        let mutable current = State.initial
        let mutable pendingRecord = nextSemantic ()
        let mutable pendingAttempt = nextAttempt ()

        let takeAttempt frontier =
            match pendingAttempt with
            | Some attempt when attempt.basedOn < frontier ->
                invalidOp (sprintf "model attempt %s references an obsolete semantic frontier" attempt.id)
            | Some attempt when attempt.basedOn = frontier ->
                pendingAttempt <- nextAttempt ()
                Some attempt
            | _ -> None

        while pendingRecord.IsSome do
            let record = pendingRecord.Value
            let attempt = takeAttempt current.head
            validateFrontier current attempt (Some record)

            let state' =
                Decide.decide current record.event
                |> Option.defaultWith (fun () ->
                    failwithf "semantic event at %A is invalid for the recovered state" record.sequence)

            if state'.head <> record.sequence then
                failwithf "semantic event sequence %A does not match folded head %A" record.sequence state'.head

            current <- state'
            pendingRecord <- nextSemantic ()

        let currentAttempt = takeAttempt current.head
        validateFrontier current currentAttempt None

        match pendingAttempt with
        | Some attempt -> invalidOp (sprintf "model attempt %s does not reference a semantic frontier" attempt.id)
        | None -> ()

        let modelPaused, openAttemptId =
            match currentAttempt with
            | Some { progress = ModelAttemptProgress.Open
                     id = id } -> true, Some id
            | Some { progress = ModelAttemptProgress.Failed _ }
            | Some { progress = ModelAttemptProgress.Interrupted _ } -> true, None
            | Some attempt -> invalidOp (sprintf "model attempt %s cannot remain at the current frontier" attempt.id)
            | None -> false, None

        let blockingEffect = validateBlockingEffects current facts.blockingEffects

        if modelPaused && blockingEffect.IsSome then
            invalidOp "a paused model attempt cannot coexist with a blocking tool effect"

        let repairSnapshot = facts.snapshot <> Some current

        if openAttemptId.IsSome || repairSnapshot then
            Store.applyRecoveryRepairs dir facts.storeIdentity current openAttemptId repairSnapshot

        let block =
            match blockingEffect, modelPaused with
            | Some attempt, false -> RecoveredBlock.EffectBlocked attempt
            | None, true -> RecoveredBlock.ModelPaused
            | None, false -> RecoveredBlock.Ready
            | Some _, true -> invalidOp "a paused model attempt cannot coexist with a blocking tool effect"

        ValidatedRecovery.Create(
            facts.storeIdentity,
            { state = current
              block = block
              pendingDeliveries = facts.pendingDeliveries }
        )
