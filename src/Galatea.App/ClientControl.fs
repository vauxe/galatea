namespace Galatea.App

open System
open Galatea.Core
open Galatea.Protocol
open Galatea.Runtime

module internal ClientControl =
    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let resolveSession (store: Store) (source: InputSource) (selected: string) =
        let identity =
            match SessionId.tryParse selected with
            | Ok id -> id
            | Error _ -> SessionId.derive [ source.principal; source.channel; selected ] |> require

        store.Session identity
        |> require
        |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

    let admit limits (store: Store) source validateBinding id request =
        try
            let now = Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            let body value = Content.text limits value |> require

            match request with
            | ControlRequest.Resolve(call, result) ->
                let output =
                    match result with
                    | Resolution.Retry text -> BlockedCallResolution.Retry(Problem.create (body text))
                    | Resolution.Failed text -> BlockedCallResolution.Failed(Problem.create (body text))
                    | Resolution.Returned text -> BlockedCallResolution.Returned(ToolOutput.Content(Some(body text)))
                    | Resolution.Check check ->
                        BlockedCallResolution.Returned(
                            ToolOutput.Check
                                { requirement = check.requirement
                                  version = check.version |> Option.map (ContentDigest.tryParse >> require)
                                  verdict = CheckResults.parseVerdict check.verdict
                                  details = body check.details }
                        )

                store.Resolve(limits, CallId.tryParse call |> require, id, source, output, now, isOperator = true)
            | _ ->
                let selected, control =
                    match request with
                    | ControlRequest.Pause session -> session, SessionControl.Pause
                    | ControlRequest.Resume session -> session, SessionControl.Resume
                    | ControlRequest.Cancel session -> session, SessionControl.Cancel
                    | ControlRequest.Close session -> session, SessionControl.Close
                    | ControlRequest.Compact session -> session, SessionControl.Compact
                    | ControlRequest.Budget(session, tokens) -> session, SessionControl.Budget tokens
                    | ControlRequest.Bind(session, binding) ->
                        let change =
                            { model = binding.model
                              reasoningEffort = binding.reasoning_effort
                              workingDirectory = binding.workdir
                              tools = binding.tools |> Option.map Set.ofList
                              readScope = binding.read_scope
                              writeScope = binding.write_scope }

                        if change = BindingChange.empty then
                            invalidOp "bind requires an execution setting to change."

                        session, SessionControl.Bind change
                    | ControlRequest.Goal goal ->
                        let definition =
                            goal.definition
                            |> Option.map (fun definition ->
                                { objective =
                                    ExactText.tryCreate limits.maxInlineUtf8Bytes definition.objective |> require
                                  requiredChecks = Set.ofList definition.requirements
                                  deadline = definition.deadline |> Option.map (Instant.tryParseUtc >> require) })

                        goal.session, SessionControl.Goal(goal.expected_revision, definition)
                    | ControlRequest.Resolve _ -> invalidOp "Expected a Session control."

                let session = (resolveSession store source selected).id

                store.ApplyControl(
                    limits,
                    session,
                    id,
                    source,
                    control,
                    now,
                    isOperator = true,
                    validateBinding = validateBinding
                )
        with
        | :? StoreFailure -> reraise ()
        | failure -> Error failure.Message
