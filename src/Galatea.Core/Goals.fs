namespace Galatea.Core

open System

[<RequireQualifiedAccess>]
type CheckVerdict =
    | Pass
    | Fail
    | Unknown

type CheckReport =
    { requirement: string
      verdict: CheckVerdict
      details: AgentContent }

type ReviewSubject = { requirement: string }

type GoalDefinition =
    { objective: ExactText
      requiredChecks: Set<string>
      deadline: Instant option }

/// `Verifying` means the model asked to complete and Runtime is running the required checks.
[<RequireQualifiedAccess>]
type GoalState =
    | Active
    | Waiting
    | Verifying
    | Completed
    | Failed
    | Cancelled

type Goal =
    {
        revision: int64
        source: InputId
        definition: GoalDefinition
        state: GoalState
        reason: ExactText
        /// The required check Calls that Runtime ran for the latest completion request.
        evidence: CallId list
        lastDecision: AttemptId option
        waitingFor: CallId list
        continuations: int
    }

[<RequireQualifiedAccess>]
type GoalAction =
    | Wait of calls: CallId list
    | Complete
    | Fail

type GoalDecision =
    { action: GoalAction
      reason: ExactText }

module Goals =
    let isOpen goal =
        match goal.state with
        | GoalState.Active
        | GoalState.Waiting
        | GoalState.Verifying -> true
        | GoalState.Completed
        | GoalState.Failed
        | GoalState.Cancelled -> false

    let validateDefinition (available: Set<string>) (definition: GoalDefinition) =
        if String.IsNullOrWhiteSpace(ExactText.value definition.objective) then
            Error "A goal requires an objective."
        elif not (Set.isSubset definition.requiredChecks available) then
            Error "Every required check must be configured."
        elif definition.deadline |> Option.exists (fun (Instant value) -> value < 0L) then
            Error "A goal deadline must be a UTC instant."
        else
            Ok()

    let validateDecision (goal: Goal) (pending: Set<CallId>) (decision: GoalDecision) =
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
        | GoalState.Active -> "active"
        | GoalState.Waiting -> "waiting"
        | GoalState.Verifying -> "verifying"
        | GoalState.Completed -> "completed"
        | GoalState.Failed -> "failed"
        | GoalState.Cancelled -> "cancelled"

    /// Completion succeeds only when every required check passed in this verification.
    let verified (requiredChecks: Set<string>) (verdicts: Map<string, CheckVerdict>) =
        requiredChecks
        |> Set.forall (fun name -> Map.tryFind name verdicts = Some CheckVerdict.Pass)
