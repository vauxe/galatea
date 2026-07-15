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
          history: SemanticRecord list
          block: RecoveredBlock
          pendingDeliveries: PendingDelivery list }

    // A class with no public constructor is deliberately used instead of a private F# union case. The generic F# JSON
    // converter can reflectively reconstruct private union/record representations, which would turn this validation
    // capability back into caller-controlled data.
    [<Sealed>]
    type ValidatedRecovery private (storeIdentity: System.Guid, plan: RecoveryPlan) =
        member _.state = plan.state
        member _.history = plan.history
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

    let private validateModelAttempts
        (state: State)
        (dueFrontiers: SemanticSeq list)
        (history: SemanticRecord list)
        (blockingEffect: EffectAttempt option)
        (attempts: ModelAttempt list)
        : bool * string option =
        let rec advanceFrontiers (target: SemanticSeq) (frontiers: SemanticSeq list) : SemanticSeq list =
            match frontiers with
            | frontier :: rest when frontier < target -> advanceFrontiers target rest
            | _ -> frontiers

        let rec advanceHistory (target: SemanticSeq) (records: SemanticRecord list) : SemanticRecord list =
            match records with
            | record :: rest when record.sequence <= target -> advanceHistory target rest
            | _ -> records

        let rec validateAttempts
            (previousBasedOn: SemanticSeq option)
            (remainingDue: SemanticSeq list)
            (remainingHistory: SemanticRecord list)
            (remainingAttempts: ModelAttempt list)
            : unit =
            match remainingAttempts with
            | [] -> ()
            | attempt :: rest ->
                match previousBasedOn with
                | Some previous when attempt.basedOn <= previous ->
                    invalidOp "model attempts are not strictly ordered by semantic frontier"
                | _ -> ()

                let dueAtAttempt = advanceFrontiers attempt.basedOn remainingDue

                match dueAtAttempt with
                | frontier :: _ when frontier = attempt.basedOn -> ()
                | _ -> invalidOp (sprintf "model attempt %s does not reference a due semantic frontier" attempt.id)

                let historyAfterAttempt = advanceHistory attempt.basedOn remainingHistory

                match attempt.progress with
                | ModelAttemptProgress.Accepted replySequence ->
                    let expectedReply = nextSequence attempt.basedOn

                    if replySequence <> expectedReply then
                        invalidOp (
                            sprintf "accepted model attempt %s does not bind the next semantic sequence" attempt.id
                        )

                    match historyAfterAttempt with
                    | { sequence = sequence; event = Reply _ } :: _ when sequence = expectedReply -> ()
                    | _ -> invalidOp (sprintf "accepted model attempt %s does not bind a semantic reply" attempt.id)
                | ModelAttemptProgress.Open when attempt.basedOn = state.head -> ()
                | ModelAttemptProgress.Open ->
                    invalidOp (sprintf "open model attempt %s is not at the current semantic frontier" attempt.id)
                | ModelAttemptProgress.Failed _
                | ModelAttemptProgress.Interrupted _ ->
                    if attempt.basedOn <> state.head then
                        let expectedContinuation = nextSequence attempt.basedOn

                        match historyAfterAttempt with
                        | { sequence = sequence; event = Input _ } :: _ when sequence = expectedContinuation -> ()
                        | _ ->
                            invalidOp (
                                sprintf
                                    "model attempt %s was bypassed without an explicit input continuation"
                                    attempt.id
                            )

                validateAttempts (Some attempt.basedOn) dueAtAttempt historyAfterAttempt rest

        validateAttempts None dueFrontiers history attempts

        let rec validateReplies
            (precedingFrontier: SemanticSeq)
            (remainingAttempts: ModelAttempt list)
            (records: SemanticRecord list)
            : unit =
            match records with
            | [] -> ()
            | record :: rest ->
                let attemptsAtOrAfter =
                    let rec advance (candidates: ModelAttempt list) : ModelAttempt list =
                        match candidates with
                        | attempt :: tail when attempt.basedOn < precedingFrontier -> advance tail
                        | _ -> candidates

                    advance remainingAttempts

                match record.event with
                | Reply _ ->
                    match attemptsAtOrAfter with
                    | { basedOn = basedOn
                        progress = ModelAttemptProgress.Accepted replySequence } :: _ when
                        basedOn = precedingFrontier && replySequence = record.sequence
                        ->
                        ()
                    | _ -> invalidOp (sprintf "semantic reply %A has no unique accepted model attempt" record.sequence)
                | _ -> ()

                validateReplies record.sequence attemptsAtOrAfter rest

        validateReplies State.initial.head attempts history

        let currentAttempt =
            attempts |> List.tryFind (fun attempt -> attempt.basedOn = state.head)

        let paused =
            match currentAttempt with
            | Some { progress = ModelAttemptProgress.Open }
            | Some { progress = ModelAttemptProgress.Failed _ }
            | Some { progress = ModelAttemptProgress.Interrupted _ } -> true
            | Some attempt -> invalidOp (sprintf "model attempt %s cannot remain at the current frontier" attempt.id)
            | None -> false

        if paused && blockingEffect.IsSome then
            invalidOp "a paused model attempt cannot coexist with a blocking tool effect"

        let openAttemptId =
            currentAttempt
            |> Option.bind (fun attempt ->
                match attempt.progress with
                | ModelAttemptProgress.Open -> Some attempt.id
                | _ -> None)

        paused, openAttemptId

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
        let mutable current = State.initial

        let mutable dueFrontiersNewestFirst =
            if Decide.due State.initial then
                [ State.initial.head ]
            else
                []

        let history = facts.history

        for record in history do
            let state' =
                Decide.decide current record.event
                |> Option.defaultWith (fun () ->
                    failwithf "semantic event at %A is invalid for the recovered state" record.sequence)

            if state'.head <> record.sequence then
                failwithf "semantic event sequence %A does not match folded head %A" record.sequence state'.head

            current <- state'

            if Decide.due state' then
                dueFrontiersNewestFirst <- state'.head :: dueFrontiersNewestFirst

        let blockingEffect = validateBlockingEffects current facts.blockingEffects

        let dueFrontiers = List.rev dueFrontiersNewestFirst

        let modelPaused, openAttemptId =
            validateModelAttempts current dueFrontiers history blockingEffect facts.modelAttempts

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
              history = history
              block = block
              pendingDeliveries = facts.pendingDeliveries }
        )
