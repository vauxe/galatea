namespace Galatea.App

open Galatea.Core
open Galatea.Protocol

module internal GoalPresentation =
    let snapshot (goal: Goal) : GoalSnapshot =
        { revision = goal.revision
          state =
            match goal.state with
            | GoalState.Active -> GoalRunState.Active
            | GoalState.Waiting -> GoalRunState.Waiting
            | GoalState.Completed -> GoalRunState.Completed
            | GoalState.Failed -> GoalRunState.Failed
            | GoalState.Cancelled -> GoalRunState.Cancelled
          objective = ExactText.value goal.definition.objective
          reason = ExactText.value goal.reason
          evidence = goal.observations |> List.map (CallId.toText >> RecordId.create) }
