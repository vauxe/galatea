namespace Galatea.Runtime

open Galatea.Core
open Galatea.Json

/// Shape of the `goal_decide` arguments. Field names are the JSON member names.
module GoalToolArguments =
    type Decision =
        { action: string
          reason: string
          observations: string list option }

module internal GoalTool =
    let toolName = "goal_decide"

    let declaration =
        ToolDeclaration.create
            toolName
            "Record waiting, completion, or failure for the authorized goal. Use this as the response's only tool. Give a reason; optionally cite retained invocation IDs in observations. Waiting suspends automatic continuation until guidance, a child notification, or resume. Completion records your judgment; select tests and reviews with ordinary tools before deciding. This tool cannot change the objective."
            (ExactText.tryCreate
                65_536L
                """{"type":"object","properties":{"action":{"type":"string","enum":["wait","complete","fail"]},"reason":{"type":"string"},"observations":{"type":"array","items":{"type":"string"}}},"required":["action","reason"],"additionalProperties":false}"""
             |> Result.defaultWith (fun error -> invalidOp error.Message))


    let private action =
        function
        | "wait" -> Ok GoalAction.Wait
        | "complete" -> Ok GoalAction.Complete
        | "fail" -> Ok GoalAction.Fail
        | _ -> Error "$.action must be one of: wait, complete, fail."

    let private observation index (value: string) =
        CallId.tryParse value
        |> Result.mapError (fun error -> sprintf "$.observations[%d] %s" index error.Message)

    let private observations (values: string list) =
        values
        |> List.mapi observation
        |> List.fold
            (fun state next ->
                match state, next with
                | Ok items, Ok item -> Ok(item :: items)
                | Error error, _
                | _, Error error -> Error error)
            (Ok [])
        |> Result.map (List.rev >> List.distinct)

    let private validate limits (dto: GoalToolArguments.Decision) =
        action dto.action
        |> Result.bind (fun selected ->
            ExactText.tryCreate limits.maxInlineUtf8Bytes dto.reason
            |> Result.mapError (fun error -> "$.reason " + error.Message)
            |> Result.bind (fun reason ->
                observations (Option.defaultValue [] dto.observations)
                |> Result.map (fun calls ->
                    let decision: GoalDecision =
                        { action = selected
                          reason = reason
                          observations = calls }

                    decision)))

    let decodeArguments limits (arguments: ExactText) =
        let raw = ExactText.value arguments

        ExactText.tryCreate limits.maxInlineUtf8Bytes raw
        |> Result.mapError _.Message
        |> Result.bind (fun _ -> StrictJson.decode<GoalToolArguments.Decision> raw)
        |> Result.bind (validate limits)
