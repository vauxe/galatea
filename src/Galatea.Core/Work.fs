namespace Galatea.Core

open System

[<RequireQualifiedAccess>]
type CheckVerdict =
    | Pass
    | Fail
    | Unknown

type CheckReport =
    { checkName: string
      verdict: CheckVerdict
      details: AgentContent }

type ReviewSubject = { checkName: string }

/// Work requested by a user or parent; continued execution is a separate policy.
type WorkDefinition =
    { objective: ExactText
      requiredChecks: Set<string>
      deadline: Instant option }

module WorkDefinition =
    let validateDeadline parent child =
        match parent, child with
        | Some bound, Some due when due <= bound -> Ok()
        | Some _, _ -> Error "Work must retain or shorten its assigned deadline."
        | _ -> Ok()

    let validateRevision (assigned: WorkDefinition) (revised: WorkDefinition) =
        if not (Set.isSubset assigned.requiredChecks revised.requiredChecks) then
            Error "Work cannot remove assigned requirements."
        else
            validateDeadline assigned.deadline revised.deadline

    let validate (available: Set<string>) (definition: WorkDefinition) =
        if String.IsNullOrWhiteSpace(ExactText.value definition.objective) then
            Error "Work requires an objective."
        elif not (Set.isSubset definition.requiredChecks available) then
            Error "Every required check must be configured."
        elif definition.deadline |> Option.exists (fun (Instant value) -> value < 0L) then
            Error "A work deadline must be a UTC instant."
        else
            Ok()

/// Query and client summary. WorkPhase owns the lifecycle and its required data.
[<RequireQualifiedAccess>]
type WorkState =
    | Active
    | Waiting
    | Verifying
    | Completed
    | Failed
    | Cancelled

[<RequireQualifiedAccess>]
type WorkPolicy =
    | ReturnWhenStopped
    | ContinueUntilAccepted

/// One completion proposal and the checks admitted specifically for that proposal.
type CompletionCandidate =
    { source: AttemptId
      checkCalls: Map<string, CallId> }

[<RequireQualifiedAccess>]
type WorkOutcome =
    | Returned
    | Accepted
    | Failed
    | Cancelled

[<RequireQualifiedAccess>]
type WorkPhase =
    | Active
    | Waiting of AttemptId * CallId list
    | Verifying of CompletionCandidate
    | Finished of WorkOutcome * CompletionCandidate option

type Work =
    { revision: int64
      source: InputId
      definition: WorkDefinition
      policy: WorkPolicy
      phase: WorkPhase
      reason: ExactText
      lastDecision: AttemptId option
      continuations: int }

    member this.state =
        match this.phase with
        | WorkPhase.Active -> WorkState.Active
        | WorkPhase.Waiting _ -> WorkState.Waiting
        | WorkPhase.Verifying _ -> WorkState.Verifying
        | WorkPhase.Finished((WorkOutcome.Returned | WorkOutcome.Accepted), _) -> WorkState.Completed
        | WorkPhase.Finished(WorkOutcome.Failed, _) -> WorkState.Failed
        | WorkPhase.Finished(WorkOutcome.Cancelled, _) -> WorkState.Cancelled

    member this.verificationCalls =
        match this.phase with
        | WorkPhase.Verifying candidate
        | WorkPhase.Finished(_, Some candidate) -> candidate.checkCalls |> Map.toList |> List.map snd
        | _ -> []

    member this.waitingFor =
        match this.phase with
        | WorkPhase.Waiting(_, calls) -> calls
        | _ -> []

[<RequireQualifiedAccess>]
type GoalAction =
    | Wait of calls: CallId list
    | Complete
    | Fail

type GoalDecision =
    { action: GoalAction
      reason: ExactText }

module Work =
    let isOpen (work: Work) =
        match work.phase with
        | WorkPhase.Finished _ -> false
        | _ -> true

    let validateDecision (goal: Work) (pending: Set<CallId>) (decision: GoalDecision) =
        if not (isOpen goal) then
            Error "This goal has ended."
        elif String.IsNullOrWhiteSpace(ExactText.value decision.reason) then
            Error "A goal decision requires a reason."
        else
            match decision.action with
            | GoalAction.Wait calls when not (Set.isSubset (Set.ofList calls) pending) ->
                Error "Waiting must name pending Calls."
            | _ -> Ok()

    let stateName =
        function
        | WorkState.Active -> "active"
        | WorkState.Waiting -> "waiting"
        | WorkState.Verifying -> "verifying"
        | WorkState.Completed -> "completed"
        | WorkState.Failed -> "failed"
        | WorkState.Cancelled -> "cancelled"

    /// Checker assertions do not certify a common artifact version or future state.
    let checksPassed (requiredChecks: Set<string>) (verdicts: Map<string, CheckVerdict>) =
        requiredChecks
        |> Set.forall (fun name -> Map.tryFind name verdicts = Some CheckVerdict.Pass)

    /// Resuming work invalidates the current proposal but retains execution history.
    let resume reason (work: Work) =
        match work.phase with
        | WorkPhase.Waiting _
        | WorkPhase.Verifying _ ->
            { work with
                phase = WorkPhase.Active
                reason = reason }
        | _ -> work

    let finish outcome reason (work: Work) =
        match work.phase with
        | WorkPhase.Finished _ -> work
        | phase ->
            let candidate =
                match phase with
                | WorkPhase.Verifying candidate -> Some candidate
                | _ -> None

            { work with
                phase = WorkPhase.Finished(outcome, candidate)
                reason = reason }

    let propose (candidate: CompletionCandidate) (work: Work) =
        if work.phase <> WorkPhase.Active then
            Error "Only active work can propose completion."
        elif
            (candidate.checkCalls |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
            <> work.definition.requiredChecks
        then
            Error "A completion candidate must bind every required check."
        elif candidate.checkCalls.IsEmpty then
            Ok(
                finish
                    (if work.policy = WorkPolicy.ReturnWhenStopped then
                         WorkOutcome.Returned
                     else
                         WorkOutcome.Accepted)
                    work.reason
                    work
            )
        else
            Ok
                { work with
                    phase = WorkPhase.Verifying candidate }

    /// Ordinary work returns observations; continued work requires every acceptance check.
    let settle verdicts (work: Work) =
        match work.phase with
        | WorkPhase.Verifying _ ->
            if work.policy = WorkPolicy.ReturnWhenStopped then
                finish WorkOutcome.Returned work.reason work
            elif checksPassed work.definition.requiredChecks verdicts then
                finish WorkOutcome.Accepted work.reason work
            else
                { work with
                    phase = WorkPhase.Active
                    continuations = work.continuations + 1 }
        | _ -> work
