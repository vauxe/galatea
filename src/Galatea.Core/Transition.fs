namespace Galatea.Core

open System.Globalization

type ValidatedChange =
    private
        { positionValue: int
          changeValue: StateChange }

module ValidatedChange =
    let position change = change.positionValue
    let change change = change.changeValue

type ValidatedCall =
    private
        { positionValue: int
          callValue: CapabilityCall }

module ValidatedCall =
    let position call = call.positionValue
    let call call = call.callValue

type ValidatedTransition =
    private
        { eventValue: EventId
          nextViewsValue: CurrentViews
          changesValue: ValidatedChange list
          callsValue: ValidatedCall list
          continuationValue: AgentContent option }

module ValidatedTransition =
    let event transition = transition.eventValue
    let nextViews transition = transition.nextViewsValue
    let changes transition = transition.changesValue
    let calls transition = transition.callsValue
    let continuation transition = transition.continuationValue

[<RequireQualifiedAccess>]
type TransitionError =
    | InvalidCurrentViewLimit of CurrentViewCollection
    | CurrentViewLimitExceeded of CurrentViewCollection
    | UnavailablePermission of DecisionPermission
    | UnselectedMutation of StateMutationTarget
    | MissingGoal of GoalId
    | MissingMemory of MemoryItemId
    | IdentityCollision of StateMutationTarget
    | IdentityFailure of IdentityError
    | DuplicateReminderKey of ReminderKey

module Transition =

    let private validateLimits limits state =
        if limits.maxGoals < 0 then
            Error(TransitionError.InvalidCurrentViewLimit CurrentViewCollection.Goals)
        elif limits.maxMemoryItems < 0 then
            Error(TransitionError.InvalidCurrentViewLimit CurrentViewCollection.MemoryItems)
        elif state.goalValues.Count > limits.maxGoals then
            Error(TransitionError.CurrentViewLimitExceeded CurrentViewCollection.Goals)
        elif state.memoryValues.Count > limits.maxMemoryItems then
            Error(TransitionError.CurrentViewLimitExceeded CurrentViewCollection.MemoryItems)
        else
            Ok()

    let private validatePermissions basis decision =
        let permissions = DecisionBasis.permissions basis

        let required =
            [ for change in Decision.changes decision do
                  yield change |> StateChange.kind |> DecisionPermission.Change

              for call in Decision.calls decision do
                  yield call |> CapabilityCall.capability |> DecisionPermission.Call

              if decision |> Decision.continuation |> Option.isSome then
                  yield DecisionPermission.Continue ]

        required
        |> List.tryPick (fun permission ->
            if DecisionPermissions.contains permission permissions then
                None
            else
                Some(TransitionError.UnavailablePermission permission))
        |> Option.map Error
        |> Option.defaultValue (Ok())

    let private mutationTarget =
        function
        | StateChange.ReplaceProfile _ -> Some StateMutationTarget.Profile
        | StateChange.ReviseGoal(id, _)
        | StateChange.ChangeGoalStatus(id, _) -> Some(StateMutationTarget.Goal id)
        | StateChange.ReviseMemory(id, _)
        | StateChange.SetMemoryPin(id, _)
        | StateChange.RetireMemory id -> Some(StateMutationTarget.Memory id)
        | StateChange.CreateGoal _
        | StateChange.CreateMemory _ -> None

    let private validateMutationSelection basis decision =
        decision
        |> Decision.changes
        |> List.tryPick (fun change ->
            change
            |> mutationTarget
            |> Option.bind (fun target ->
                if basis |> DecisionBasis.stateRevision target |> Option.isSome then
                    None
                else
                    Some(TransitionError.UnselectedMutation target)))
        |> Option.map Error
        |> Option.defaultValue (Ok())

    let private validateCallIndependence decision =
        decision
        |> Decision.calls
        |> List.fold
            (fun (keys, duplicate) call ->
                match duplicate, call with
                | Some _, _ -> keys, duplicate
                | None, CapabilityCall.ScheduleReminder(key, _, _)
                | None, CapabilityCall.CancelReminder key when Set.contains key keys -> keys, Some key
                | None, CapabilityCall.ScheduleReminder(key, _, _)
                | None, CapabilityCall.CancelReminder key -> Set.add key keys, None
                | None, _ -> keys, None)
            (Set.empty, None)
        |> snd
        |> Option.map (TransitionError.DuplicateReminderKey >> Error)
        |> Option.defaultValue (Ok())

    let private deriveGoal eventId (position: int) =
        GoalId.derive
            [ EventId.toText eventId
              "goal"
              position.ToString(CultureInfo.InvariantCulture) ]
        |> Result.mapError TransitionError.IdentityFailure

    let private deriveMemory eventId (position: int) =
        MemoryItemId.derive
            [ EventId.toText eventId
              "memory"
              position.ToString(CultureInfo.InvariantCulture) ]
        |> Result.mapError TransitionError.IdentityFailure

    let private accepted position change state =
        state,
        { positionValue = position
          changeValue = change }

    let private apply event initialState (state, acceptedChanges) (position, change) =
        let accept nextState =
            let next, acceptedChange = accepted position change nextState
            Ok(next, acceptedChange :: acceptedChanges)

        match change with
        | StateChange.ReplaceProfile content ->
            let profile = Profile.create content
            accept { state with profileValue = profile }
        | StateChange.CreateGoal content ->
            deriveGoal (AgentEvent.id event) position
            |> Result.bind (fun id ->
                if
                    Map.containsKey id initialState.goalValues
                    || Map.containsKey id state.goalValues
                then
                    Error(TransitionError.IdentityCollision(StateMutationTarget.Goal id))
                else
                    let goal = Goal.create id content GoalStatus.Active

                    accept
                        { state with
                            goalValues = Map.add id goal state.goalValues })
        | StateChange.ReviseGoal(id, content) ->
            match Map.tryFind id state.goalValues with
            | None -> Error(TransitionError.MissingGoal id)
            | Some current ->
                let goal = Goal.create id content (Goal.status current)

                accept
                    { state with
                        goalValues = Map.add id goal state.goalValues }
        | StateChange.ChangeGoalStatus(id, status) ->
            match Map.tryFind id state.goalValues with
            | None -> Error(TransitionError.MissingGoal id)
            | Some current ->
                accept
                    { state with
                        goalValues =
                            if GoalStatus.isCurrent status then
                                Goal.create id (Goal.content current) status
                                |> fun goal -> Map.add id goal state.goalValues
                            else
                                Map.remove id state.goalValues }
        | StateChange.CreateMemory(body, pin) ->
            deriveMemory (AgentEvent.id event) position
            |> Result.bind (fun id ->
                if
                    Map.containsKey id initialState.memoryValues
                    || Map.containsKey id state.memoryValues
                then
                    Error(TransitionError.IdentityCollision(StateMutationTarget.Memory id))
                else
                    let memory = Memory.create id body pin

                    accept
                        { state with
                            memoryValues = Map.add id memory state.memoryValues })
        | StateChange.ReviseMemory(id, body) ->
            match Map.tryFind id state.memoryValues with
            | None -> Error(TransitionError.MissingMemory id)
            | Some current ->
                let memory = Memory.create id body (Memory.pin current)

                accept
                    { state with
                        memoryValues = Map.add id memory state.memoryValues }
        | StateChange.SetMemoryPin(id, pin) ->
            match Map.tryFind id state.memoryValues with
            | None -> Error(TransitionError.MissingMemory id)
            | Some current ->
                let memory = Memory.create id (Memory.body current) pin

                accept
                    { state with
                        memoryValues = Map.add id memory state.memoryValues }
        | StateChange.RetireMemory id ->
            if Map.containsKey id state.memoryValues then
                accept
                    { state with
                        memoryValues = Map.remove id state.memoryValues }
            else
                Error(TransitionError.MissingMemory id)

    let private applyChanges event state decision =
        decision
        |> Decision.changes
        |> List.indexed
        |> List.fold
            (fun result change -> result |> Result.bind (fun current -> apply event state current change))
            (Ok(state, []))
        |> Result.map (fun (next, reversed) -> next, List.rev reversed)

    let private validatedCalls decision =
        decision
        |> Decision.calls
        |> List.mapi (fun position call ->
            { positionValue = position
              callValue = call })

    let validate limits state event basis decision =
        validateLimits limits state
        |> Result.bind (fun () -> validatePermissions basis decision)
        |> Result.bind (fun () -> validateMutationSelection basis decision)
        |> Result.bind (fun () -> validateCallIndependence decision)
        |> Result.bind (fun () -> applyChanges event state decision)
        |> Result.bind (fun (next, changes) ->
            validateLimits limits next
            |> Result.map (fun () ->
                { eventValue = AgentEvent.id event
                  nextViewsValue = next
                  changesValue = changes
                  callsValue = validatedCalls decision
                  continuationValue = Decision.continuation decision }))
