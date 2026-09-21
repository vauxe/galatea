namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

module internal ClientControl =
    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let private text (request: JsonElement) name =
        let value = request.GetProperty(name: string)

        if value.ValueKind <> JsonValueKind.String then
            invalidOp (name + " must be text.")

        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

    let admit limits (store: Store) source isOperator id (request: JsonElement) =
        try
            let control = text request "control"

            let fields =
                match control with
                | "resolve" -> [ "call"; "resolution"; "text" ]
                | "budget" -> [ "session"; "tokens" ]
                | _ -> [ "session" ]

            let allowed = set ([ "kind"; "id"; "control" ] @ fields)

            if
                request.EnumerateObject()
                |> Seq.exists (fun field -> not (Set.contains field.Name allowed))
            then
                invalidOp "Unknown control field."

            let now = Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

            if control = "resolve" then
                let call = text request "call" |> CallId.tryParse |> require
                let evidence = text request "text" |> Content.text limits |> require

                let resolution =
                    match text request "resolution" with
                    | "retry" -> BlockedCallResolution.Retry(Problem.create evidence)
                    | "returned" -> BlockedCallResolution.Returned(Some evidence)
                    | "failed" -> BlockedCallResolution.Failed(Problem.create evidence)
                    | _ -> invalidOp "resolution must be retry, returned, or failed."

                store.Resolve(limits, call, id, source, resolution, now, isOperator = isOperator)
            else
                let session = text request "session" |> SessionId.tryParse |> require

                let value =
                    match control with
                    | "compact" -> SessionControl.Compact
                    | "pause" -> SessionControl.Pause
                    | "resume" -> SessionControl.Resume
                    | "cancel" -> SessionControl.Cancel
                    | "close" -> SessionControl.Close
                    | "budget" -> SessionControl.Budget(request.GetProperty("tokens").GetInt64())
                    | _ -> invalidOp "Unsupported control."

                store.ApplyControl(limits, session, id, source, value, now, isOperator = isOperator)
        with failure ->
            Error failure.Message
