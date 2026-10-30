namespace Galatea.Runtime

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.Core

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


    let private string (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String then
            invalidOp "Expected a string."

        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "Expected a string.")

    let rec private distinctFields (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Object ->
            let names = HashSet<string>(StringComparer.Ordinal)

            for field in value.EnumerateObject() do
                if not (names.Add field.Name) then
                    invalidOp ("Duplicate goal decision field: " + field.Name)

                distinctFields field.Value
        | JsonValueKind.Array ->
            for item in value.EnumerateArray() do
                distinctFields item
        | _ -> ()

    let decodeArguments limits (arguments: ExactText) =
        try
            let raw = ExactText.value arguments

            ExactText.tryCreate limits.maxInlineUtf8Bytes raw
            |> Result.mapError _.Message
            |> Result.defaultWith invalidOp
            |> ignore

            use document = JsonDocument.Parse raw
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                invalidOp "A goal decision must return a JSON object."

            distinctFields root
            let action = root.GetProperty "action" |> string

            let fields = set [ "action"; "reason"; "observations" ]

            for field in root.EnumerateObject() do
                if not (Set.contains field.Name fields) then
                    invalidOp ("Unexpected goal decision field: " + field.Name)

            let text field =
                root.GetProperty(field: string)
                |> string
                |> ExactText.tryCreate limits.maxInlineUtf8Bytes
                |> Result.mapError _.Message
                |> Result.defaultWith invalidOp

            let calls field =
                root.GetProperty(field: string).EnumerateArray()
                |> Seq.map (
                    string
                    >> CallId.tryParse
                    >> Result.mapError _.Message
                    >> Result.defaultWith invalidOp
                )
                |> Seq.toList

            let selected =
                match action with
                | "wait" -> GoalAction.Wait
                | "complete" -> GoalAction.Complete
                | "fail" -> GoalAction.Fail
                | _ -> invalidOp "Unknown goal action."

            Ok
                { action = selected
                  reason = text "reason"
                  observations =
                    match root.TryGetProperty "observations" with
                    | true, _ -> calls "observations" |> List.distinct
                    | _ -> [] }
        with failure ->
            Error failure.Message
