namespace Galatea.Runtime

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.Core

module internal GoalPolicy =
    let toolName = "goal_decide"
    let fingerprint = "goal-decide:v1"

    let declaration =
        { name = toolName
          description =
            "Decide how the authorized goal proceeds. Call this as the only tool in its response. Use continue with a concrete next action, wait for needed input or pending Calls, complete with passing configured checks for exact versions, or fail. progress cites recorded result Call IDs; relevant cites unfinished Call IDs. Never change the objective or required checks. Missing or failed evidence prevents completion; call check to obtain it or status to inspect available evidence and result Call IDs."
          inputSchema =
            ExactText.tryCreate
                65_536L
                """{"type":"object","properties":{"action":{"type":"string","enum":["continue","wait","complete","fail"]},"reason":{"type":"string"},"progress":{"type":"array","items":{"type":"string"}},"relevant":{"type":"array","items":{"type":"string"}},"next":{"type":"string"},"versions":{"type":"object","additionalProperties":{"type":"string"}},"evidence":{"type":"array","items":{"type":"string"}}},"required":["action","reason","progress","relevant"],"additionalProperties":false}"""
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
                | "continue"
                | "wait" -> [ "next" ]
                | "complete" -> [ "versions"; "evidence" ]
                | "fail" -> []
                | _ -> invalidOp "Unknown goal action."

            let fields = set ([ "action"; "reason"; "progress"; "relevant" ] @ extra)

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
                | "continue" -> GoalAction.Continue(text "next")
                | "wait" -> GoalAction.Wait(text "next")
                | "complete" ->
                    let versions =
                        root.GetProperty("versions").EnumerateObject()
                        |> Seq.map (fun field -> field.Name, string field.Value |> ContentDigest.tryParse |> require)
                        |> Map.ofSeq

                    GoalAction.Complete(versions, calls "evidence")
                | _ -> GoalAction.Fail

            Ok
                { action = selected
                  reason = text "reason"
                  progress = calls "progress"
                  relevant = calls "relevant" }
        with failure ->
            Error failure.Message
