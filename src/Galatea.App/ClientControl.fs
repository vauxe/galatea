namespace Galatea.App

open System
open Galatea.Core
open Galatea.Protocol
open Galatea.Runtime

module internal ClientControl =
    let resolveSession (store: Store) (selected: string) =
        let identity =
            match SessionId.tryParse selected with
            | Ok id -> Ok id
            | Error _ -> SessionId.ofSelector selected

        identity
        |> Result.mapError _.Message
        |> Result.bind store.Session
        |> Result.bind (function
            | Some session -> Ok session
            | None -> Error "Session is unavailable.")

    let admit limits (store: Store) validateBinding id request =
        let parsed =
            match request with
            | ControlRequest.Pause session -> Ok(session, SessionControl.Pause)
            | ControlRequest.Resume session -> Ok(session, SessionControl.Resume)
            | ControlRequest.Cancel session -> Ok(session, SessionControl.Cancel)
            | ControlRequest.Close session -> Ok(session, SessionControl.Close)
            | ControlRequest.Compact session -> Ok(session, SessionControl.Compact)
            | ControlRequest.WithdrawInput(session, input) ->
                EntryId.tryParse input
                |> Result.mapError _.Message
                |> Result.map (fun entry -> session, SessionControl.WithdrawInput entry)
            | ControlRequest.Budget(session, tokens) -> Ok(session, SessionControl.Budget tokens)
            | ControlRequest.Bind(session, binding) ->
                let change =
                    { model = binding.model
                      reasoningEffort = binding.reasoning_effort
                      workingDirectory = binding.workdir
                      tools = binding.tools |> Option.map Set.ofList
                      readScope = binding.read_scope
                      writeScope = binding.write_scope }

                if change = BindingChange.empty then
                    Error "bind requires an execution setting to change."
                else
                    Ok(session, SessionControl.Bind change)
            | ControlRequest.Goal goal ->
                let definition: Result<TaskDefinition option, string> =
                    match goal.definition with
                    | None -> Ok None
                    | Some definition ->
                        ExactText.tryCreate limits.maxInlineUtf8Bytes definition.objective
                        |> Result.mapError _.Message
                        |> Result.map (fun objective -> Some { objective = objective })

                definition
                |> Result.map (fun definition -> goal.session, SessionControl.Goal(goal.expected_revision, definition))

        parsed
        |> Result.bind (fun (selected, control) ->
            resolveSession store selected
            |> Result.bind (fun session ->
                let now = Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

                store.ApplyControl(
                    limits,
                    session.id,
                    id,
                    InputSource.User,
                    control,
                    now,
                    validateBinding = validateBinding
                )))
