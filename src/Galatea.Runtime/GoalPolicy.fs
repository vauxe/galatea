namespace Galatea.Runtime

open Galatea.Core

module internal GoalPolicy =
    let resetNoProgress = 0

    let withoutProgress noProgress = noProgress + 1

    let afterContinuation hasNewProgress noProgress =
        if hasNewProgress then
            resetNoProgress
        else
            withoutProgress noProgress

    let shouldPause (maximum: int) (noProgress: int) = noProgress >= maximum

    let initialContinuation objective =
        "Pursue the authorized objective:\n"
        + ExactText.value objective
        + "\nUse goal_decide to continue, wait, complete, or fail. Run configured checks with check before requesting completion; cite their exact versions and Call IDs. The objective and required checks remain fixed."

    let wakeContinuation =
        "The work named in your goal wait has produced a result. Inspect it and use goal_decide for the next action."

    let missingDecisionReminder =
        "The authorized goal remains active. Continue the next useful action or call goal_decide to wait, complete with valid check evidence, or fail. A final response alone does not complete the goal."
