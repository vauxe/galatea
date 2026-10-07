namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Protocol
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

    let resolveSession (store: Store) (source: InputSource) (selected: string) =
        let identity =
            match SessionId.tryParse selected with
            | Ok id -> id
            | Error _ -> SessionId.derive [ source.principal; source.channel; selected ] |> require

        store.Session identity
        |> require
        |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

    let admitGoal limits (store: Store) source id (request: GoalRequest) =
        try
            let session = (resolveSession store source request.session).id

            let definition =
                request.definition
                |> Option.map (fun definition ->
                    { objective = ExactText.tryCreate limits.maxInlineUtf8Bytes definition.objective |> require
                      requiredChecks = Set.ofList definition.requirements
                      deadline = definition.deadline |> Option.map (Instant.tryParseUtc >> require) })

            store.ApplyControl(
                limits,
                session,
                id,
                source,
                SessionControl.Goal(request.expected_revision, definition),
                Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                isOperator = true
            )
        with failure ->
            Error failure.Message

    let admit limits (store: Store) source validateBinding id (control: ControlOperation) (request: JsonElement) =
        try
            let fields =
                match control with
                | ControlOperation.Resolve -> [ "call"; "resolution"; "text" ]
                | ControlOperation.Budget -> [ "session"; "tokens" ]
                | ControlOperation.Bind ->
                    [ "session"
                      "model"
                      "reasoning_effort"
                      "workdir"
                      "tools"
                      "read_scope"
                      "write_scope" ]
                | _ -> [ "session" ]

            let allowed = set fields

            if
                request.EnumerateObject()
                |> Seq.exists (fun field -> not (Set.contains field.Name allowed))
            then
                invalidOp "Unknown control field."

            let now = Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

            if control = ControlOperation.Resolve then
                let call = text request "call" |> CallId.tryParse |> require
                let evidence = text request "text" |> Content.text limits |> require

                let resolution =
                    match text request "resolution" with
                    | "retry" -> BlockedCallResolution.Retry(Problem.create evidence)
                    | "returned" -> BlockedCallResolution.Returned(Some evidence)
                    | "failed" -> BlockedCallResolution.Failed(Problem.create evidence)
                    | _ -> invalidOp "resolution must be retry, returned, or failed."

                store.Resolve(limits, call, id, source, resolution, now, isOperator = true)
            else
                let session = (resolveSession store source (text request "session")).id

                let value =
                    match control with
                    | ControlOperation.Compact -> SessionControl.Compact
                    | ControlOperation.Pause -> SessionControl.Pause
                    | ControlOperation.Resume -> SessionControl.Resume
                    | ControlOperation.Cancel -> SessionControl.Cancel
                    | ControlOperation.Close -> SessionControl.Close
                    | ControlOperation.Goal -> invalidOp "Goal changes require a typed goal request."
                    | ControlOperation.Bind ->
                        let strings name =
                            ProviderJson.field request name
                            |> Option.map (ProviderJson.items >> List.map ProviderJson.asString)

                        let change =
                            { model = ProviderJson.optionalString request "model"
                              reasoningEffort =
                                ProviderJson.field request "reasoning_effort"
                                |> Option.map (fun value ->
                                    if value.ValueKind = JsonValueKind.Null then
                                        None
                                    else
                                        Some(ProviderJson.asString value))
                              workingDirectory = ProviderJson.optionalString request "workdir"
                              tools = strings "tools" |> Option.map Set.ofList
                              readScope = strings "read_scope"
                              writeScope = strings "write_scope" }

                        if change = BindingChange.empty then
                            invalidOp "bind requires an execution setting to change."

                        SessionControl.Bind change
                    | ControlOperation.Budget -> SessionControl.Budget(request.GetProperty("tokens").GetInt64())
                    | ControlOperation.Resolve -> invalidOp "Resolution requires a Call."

                store.ApplyControl(
                    limits,
                    session,
                    id,
                    source,
                    value,
                    now,
                    isOperator = true,
                    validateBinding = validateBinding
                )
        with failure ->
            Error failure.Message
