namespace Galatea.App

open System
open Galatea.Core
open Galatea.Protocol

module internal GoalPresentation =
    let snapshot (goal: Goal) : GoalSnapshot =
        { revision = goal.revision
          state =
            match goal.state with
            | GoalState.Active -> "active"
            | GoalState.Waiting -> "waiting"
            | GoalState.Completed -> "completed"
            | GoalState.Failed -> "failed"
            | GoalState.Cancelled -> "cancelled"
          objective = ExactText.value goal.definition.objective
          requirements = Set.toList goal.definition.requiredChecks
          deadline =
            goal.definition.deadline
            |> Option.map (fun (Instant instant) ->
                DateTimeOffset
                    .FromUnixTimeMilliseconds(instant)
                    .UtcDateTime.ToString("O", Globalization.CultureInfo.InvariantCulture))
          reason = ExactText.value goal.reason
          versions = goal.versions |> Map.map (fun _ digest -> ContentDigest.toText digest)
          evidence = goal.evidence |> List.map CallId.toText
          waiting_for = goal.waitingFor |> List.map CallId.toText }
