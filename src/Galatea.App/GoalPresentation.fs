namespace Galatea.App

open System
open Galatea.Core
open Galatea.Protocol

module internal GoalPresentation =
    let snapshot (goal: Work) : GoalSnapshot =
        { revision = goal.revision
          state = Work.stateName goal.state
          objective = ExactText.value goal.definition.objective
          requirements = Set.toList goal.definition.requiredChecks
          deadline =
            goal.definition.deadline
            |> Option.map (fun (Instant instant) ->
                DateTimeOffset
                    .FromUnixTimeMilliseconds(instant)
                    .UtcDateTime.ToString("O", Globalization.CultureInfo.InvariantCulture))
          reason = ExactText.value goal.reason
          evidence = goal.verificationCalls |> List.map CallId.toText
          waiting_for = goal.waitingFor |> List.map CallId.toText }
