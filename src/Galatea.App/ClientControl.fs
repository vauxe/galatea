namespace Galatea.App

open System
open Galatea.Core
open Galatea.Protocol
open Galatea.Runtime

module internal ClientControl =

    let resolveSession (store: Store) (selected: string) =
        let identity =
            match SessionId.tryParse selected with
            | Ok id -> id
            | Error _ -> SessionId.ofSelector selected |> Failures.require

        store.Session identity
        |> Failures.require
        |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

    let admit limits (store: Store) validateBinding id request =
        try
            let now = Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

            let selected, control =
                match request with
                | ControlRequest.Pause session -> session, SessionControl.Pause
                | ControlRequest.Resume session -> session, SessionControl.Resume
                | ControlRequest.Cancel session -> session, SessionControl.Cancel
                | ControlRequest.Close session -> session, SessionControl.Close
                | ControlRequest.Compact session -> session, SessionControl.Compact
                | ControlRequest.WithdrawInput(session, input) ->
                    session, SessionControl.WithdrawInput(EntryId.tryParse input |> Failures.require)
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
                    let definition: TaskDefinition option =
                        goal.definition
                        |> Option.map (fun definition ->
                            { objective =
                                ExactText.tryCreate limits.maxInlineUtf8Bytes definition.objective
                                |> Failures.require })

                    goal.session, SessionControl.Goal(goal.expected_revision, definition)

            let session = (resolveSession store selected).id

            store.ApplyControl(limits, session, id, InputSource.User, control, now, validateBinding = validateBinding)
        with
        | :? StoreFailure -> reraise ()
        | failure -> Error failure.Message
