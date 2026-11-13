namespace Galatea.App

open System
open Galatea.Core
open Galatea.Protocol
open Galatea.Runtime
open ResultWorkflow

module internal ClientControl =
    let private entry value =
        EntryId.tryParse value |> Result.mapError _.Message

    let resolveSession (store: Store) (selected: string) =
        result {
            let! id =
                match SessionId.tryParse selected with
                | Ok id -> Ok id
                | Error _ -> SessionId.ofSelector selected
                |> Result.mapError _.Message

            let! session = store.Session id
            return! session |> ofOption "Session is unavailable."
        }

    let admit limits (store: Store) validateBinding id request =
        result {
            let! selected, control =
                match request with
                | ControlRequest.Pause session -> Ok(session, SessionControl.Pause)
                | ControlRequest.Resume session -> Ok(session, SessionControl.Resume)
                | ControlRequest.Cancel session -> Ok(session, SessionControl.Cancel)
                | ControlRequest.Close session -> Ok(session, SessionControl.Close)
                | ControlRequest.Compact session -> Ok(session, SessionControl.Compact)
                | ControlRequest.WithdrawInput(session, input) ->
                    entry input
                    |> Result.map (fun value -> session, SessionControl.WithdrawInput value)
                | ControlRequest.Rewind(session, before) ->
                    entry before |> Result.map (fun value -> session, SessionControl.Rewind value)
                | ControlRequest.Fork(session, selector, before) ->
                    traverseOption entry before
                    |> Result.map (fun value -> session, SessionControl.Fork(selector, value))
                | ControlRequest.Budget(session, tokens) -> Ok(session, SessionControl.Budget tokens)
                | ControlRequest.Bind(session, binding) ->
                    let change =
                        { model = binding.model
                          reasoningEffort = binding.reasoning_effort
                          workingDirectory = binding.workdir
                          tools = binding.tools |> Option.map Set.ofList }

                    if change = BindingChange.empty then
                        Error "bind requires an execution setting to change."
                    else
                        Ok(session, SessionControl.Bind change)
                | ControlRequest.Goal goal ->
                    goal.definition
                    |> traverseOption (fun d ->
                        ExactText.tryCreate limits.maxInlineUtf8Bytes d.objective
                        |> Result.mapError _.Message)
                    |> Result.map (fun d -> goal.session, SessionControl.Goal(goal.expected_revision, d))

            let! session = resolveSession store selected
            let now = Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

            return!
                store.ApplyControl(
                    limits,
                    session.id,
                    id,
                    InputSource.User,
                    control,
                    now,
                    validateBinding = validateBinding
                )
        }
