namespace Galatea.App

open System
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal TimerTool =
    let create limits (store: Store) =
        let declaration =
            BuiltinTools.declaration
                "timer"
                "Schedule a UTC reminder or cancel one by its handle. Scheduling returns immediately; the reminder arrives later, including after restart."
                """{"type":"object","properties":{"operation":{"type":"string","enum":["schedule","cancel"]},"due":{"type":"string","description":"UTC ISO 8601 instant, ending in Z"},"text":{"type":"string"},"handle":{"type":"string"}},"required":["operation"],"additionalProperties":false}"""

        let require =
            function
            | Ok value -> value
            | Error reason -> invalidOp (sprintf "%A" reason)

        { declaration = declaration
          isAvailable = fun _ -> true
          bind = ToolAdapter.binding (declaration.contractKey) ReplayPolicy.Repeatable (fun _ _ -> Ok None)
          reconcile = None
          execute =
            fun context call _ ->
                task {
                    try
                        let arguments =
                            MachineJson.parseObject "timer arguments" (ExactText.value call.arguments)
                            |> require

                        let text name = ProviderJson.stringField arguments name
                        let operation = text "operation"

                        let accepted =
                            if operation = "schedule" then
                                [ "operation"; "due"; "text" ]
                            else
                                [ "operation"; "handle" ]

                        for property in arguments.EnumerateObject() do
                            if not (List.contains property.Name accepted) then
                                invalidOp "Unexpected timer argument."

                        let result =
                            match operation with
                            | "schedule" ->
                                let (Instant due) = text "due" |> Instant.tryParseUtc |> require

                                let body = Content.text limits (text "text") |> require
                                store.ScheduleTimer(limits, context.callId, Instant due, body) |> require

                                JsonSerializer.Serialize
                                    {| status = "pending"
                                       handle = CallId.toText context.callId
                                       due = due |}
                            | "cancel" ->
                                let handle = CallId.tryParse (text "handle") |> require
                                let state = store.CancelTimer(context.callId, handle) |> require

                                JsonSerializer.Serialize
                                    {| status = state
                                       handle = CallId.toText handle |}
                            | _ -> invalidOp "Unknown timer operation."

                        return CallOutcome.Returned(ToolOutput.Content(Some(Content.resultText result)))
                    with
                    | :? StoreFailure as failure -> return raise failure
                    | failure ->
                        return CallOutcome.Refused(Problem.create (Content.text limits failure.Message |> require))
                } }
