namespace Galatea.Core

open System

/// An authorized objective.
type TaskDefinition = { objective: ExactText }

module TaskDefinition =
    let validate (definition: TaskDefinition) =
        if String.IsNullOrWhiteSpace(ExactText.value definition.objective) then
            Error "An objective is required."
        else
            Ok()

[<RequireQualifiedAccess>]
type GoalState =
    | Active
    | Waiting
    | Completed
    | Failed
    | Cancelled

/// Optional continuation authority. Ordinary child assignments do not create a Goal.
type Goal =
    { revision: int64
      source: EntryId
      definition: TaskDefinition
      state: GoalState
      reason: ExactText
      observations: CallId list
      lastDecision: CallId option
      continuations: int }

[<RequireQualifiedAccess>]
type GoalAction =
    | Wait
    | Complete
    | Fail

type GoalDecision =
    { action: GoalAction
      reason: ExactText
      observations: CallId list }

/// Facts read together before accepting a decision from a model request.
type GoalDecisionContext =
    { revision: int64 option
      cancelled: bool
      unseenGuidance: bool
      newerRequest: bool }

module Goal =
    let validateContext (goal: Goal) context =
        if context.revision <> Some goal.revision || context.cancelled then
            Error "The goal decision belongs to an obsolete goal revision."
        elif context.unseenGuidance then
            Error "New guidance must be read before deciding the goal."
        elif context.newerRequest then
            Error "A newer model request superseded this goal decision."
        else
            Ok()

    let isOpen (goal: Goal) =
        goal.state = GoalState.Active || goal.state = GoalState.Waiting

    let validateDecision (goal: Goal) (decision: GoalDecision) =
        if not (isOpen goal) then
            Error "This goal has ended."
        elif String.IsNullOrWhiteSpace(ExactText.value decision.reason) then
            Error "A goal decision requires a reason."
        else
            Ok()

    let stateName =
        function
        | GoalState.Active -> "active"
        | GoalState.Waiting -> "waiting"
        | GoalState.Completed -> "completed"
        | GoalState.Failed -> "failed"
        | GoalState.Cancelled -> "cancelled"

    let resume reason (goal: Goal) =
        if goal.state = GoalState.Waiting then
            { goal with
                state = GoalState.Active
                reason = reason }
        else
            goal

    let finish state reason (goal: Goal) =
        if isOpen goal then
            { goal with
                state = state
                reason = reason }
        else
            goal
