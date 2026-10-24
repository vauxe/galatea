namespace Galatea.App

open Galatea.Core
open Galatea.Protocol

module internal GoalPresentation =
    let snapshot (goal: Goal) : GoalSnapshot =
        { revision = goal.revision
          state = Goal.stateName goal.state
          objective = ExactText.value goal.definition.objective
          reason = ExactText.value goal.reason
          evidence = goal.observations |> List.map CallId.toText }
