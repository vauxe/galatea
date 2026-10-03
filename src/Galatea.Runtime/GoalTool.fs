namespace Galatea.Runtime

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.Core

module internal GoalTool =
    let toolName = "goal_decide"
    let fingerprint = "goal-decide:v2"

    let declaration =
        { name = toolName
          description =
            "Wait, complete, or fail the authorized goal. Call this as the only tool in its response. Otherwise continue working with ordinary tools. For wait, reason explains the needed input or work and calls lists pending Call IDs; use an empty list when waiting for new input. Complete requires passing configured checks for exact versions. Never change the objective or required checks. Call check to obtain evidence or status to inspect it and unfinished Calls."
          inputSchema =
            ExactText.tryCreate
                65_536L
                """{"type":"object","properties":{"action":{"type":"string","enum":["wait","complete","fail"]},"reason":{"type":"string"},"calls":{"type":"array","items":{"type":"string"}},"versions":{"type":"object","additionalProperties":{"type":"string"}},"evidence":{"type":"array","items":{"type":"string"}}},"required":["action","reason"],"additionalProperties":false}"""
            |> Result.defaultWith (fun error -> invalidOp (string error))
          contractKey = fingerprint }

    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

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

            ExactText.tryCreate limits.maxInlineUtf8Bytes raw |> require |> ignore
            use document = JsonDocument.Parse raw
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                invalidOp "A goal decision must return a JSON object."

            distinctFields root
            let action = root.GetProperty "action" |> string

            let extra =
                match action with
                | "wait" -> [ "calls" ]
                | "complete" -> [ "versions"; "evidence" ]
                | "fail" -> []
                | _ -> invalidOp "Unknown goal action."

            let fields = set ([ "action"; "reason" ] @ extra)

            for field in root.EnumerateObject() do
                if not (Set.contains field.Name fields) then
                    invalidOp ("Unexpected goal decision field: " + field.Name)

            let text field =
                root.GetProperty(field: string)
                |> string
                |> ExactText.tryCreate limits.maxInlineUtf8Bytes
                |> require

            let calls field =
                root.GetProperty(field: string).EnumerateArray()
                |> Seq.map (string >> CallId.tryParse >> require)
                |> Seq.toList

            let selected =
                match action with
                | "wait" -> GoalAction.Wait(calls "calls")
                | "complete" ->
                    let versions =
                        root.GetProperty("versions").EnumerateObject()
                        |> Seq.map (fun field -> field.Name, string field.Value |> ContentDigest.tryParse |> require)
                        |> Map.ofSeq

                    GoalAction.Complete(versions, calls "evidence")
                | _ -> GoalAction.Fail

            Ok
                { action = selected
                  reason = text "reason" }
        with failure ->
            Error failure.Message
