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

module Goal =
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
