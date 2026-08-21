namespace Galatea.Core

open System.Globalization

type ValidatedEffect =
    private
        { positionValue: int
          effectValue: Effect }

module ValidatedEffect =
    let position effect = effect.positionValue
    let effect effect = effect.effectValue

type ValidatedTransition =
    private
        { eventValue: EventId
          nextViewsValue: CurrentViews
          effectsValue: ValidatedEffect list }

module ValidatedTransition =
    let event transition = transition.eventValue
    let nextViews transition = transition.nextViewsValue
    let effects transition = transition.effectsValue

[<RequireQualifiedAccess>]
type TransitionError =
    | InvalidCurrentViewLimit of CurrentViewCollection
    | CurrentViewLimitExceeded of CurrentViewCollection
    | UnavailableEffect of EffectCapability
    | MissingGoal of GoalId
    | MissingMemory of MemoryItemId
    | IdentityCollision of StateMutationTarget
    | IdentityFailure of IdentityError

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

    let private validateCapabilities capabilities decision =
        decision
        |> Decision.effects
        |> List.tryPick (fun effect ->
            let required = Effect.capability effect

            if EffectCapabilities.contains required capabilities then
                None
            else
                Some(TransitionError.UnavailableEffect required))
        |> Option.map Error
        |> Option.defaultValue (Ok())

    let private deriveGoal eventId (position: int) =
        GoalId.derive [ EventId.toText eventId; position.ToString(CultureInfo.InvariantCulture) ]
        |> Result.mapError TransitionError.IdentityFailure

    let private deriveMemory eventId (position: int) =
        MemoryItemId.derive [ EventId.toText eventId; position.ToString(CultureInfo.InvariantCulture) ]
        |> Result.mapError TransitionError.IdentityFailure

    let private accepted position effect state =
        state,
        { positionValue = position
          effectValue = effect }

    let private apply event initialState (state, acceptedEffects) (position, effect) =
        let accept nextState =
            let next, accepted = accepted position effect nextState
            Ok(next, accepted :: acceptedEffects)

        match effect with
        | Effect.ReplaceProfile content ->
            let profile = Profile.create content
            accept { state with profileValue = profile }
        | Effect.CreateGoal content ->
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
        | Effect.ReviseGoal(id, content) ->
            match Map.tryFind id state.goalValues with
            | None -> Error(TransitionError.MissingGoal id)
            | Some current ->
                let goal = Goal.create id content (Goal.status current)

                accept
                    { state with
                        goalValues = Map.add id goal state.goalValues }
        | Effect.ChangeGoalStatus(id, status) ->
            match Map.tryFind id state.goalValues with
            | None -> Error(TransitionError.MissingGoal id)
            | Some current ->
                let goal = Goal.create id (Goal.content current) status

                accept
                    { state with
                        goalValues = Map.add id goal state.goalValues }
        | Effect.CreateMemory(body, pin) ->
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
        | Effect.ReviseMemory(id, body) ->
            match Map.tryFind id state.memoryValues with
            | None -> Error(TransitionError.MissingMemory id)
            | Some current ->
                let memory = Memory.create id body (Memory.pin current)

                accept
                    { state with
                        memoryValues = Map.add id memory state.memoryValues }
        | Effect.SetMemoryPin(id, pin) ->
            match Map.tryFind id state.memoryValues with
            | None -> Error(TransitionError.MissingMemory id)
            | Some current ->
                let memory = Memory.create id (Memory.body current) pin

                accept
                    { state with
                        memoryValues = Map.add id memory state.memoryValues }
        | Effect.RetireMemory id ->
            if Map.containsKey id state.memoryValues then
                accept
                    { state with
                        memoryValues = Map.remove id state.memoryValues }
            else
                Error(TransitionError.MissingMemory id)
        | Effect.Reply _
        | Effect.CallTool _
        | Effect.ScheduleReminder _
        | Effect.CancelReminder _
        | Effect.Continue _ -> accept state

    let private applyAll event state decision =
        decision
        |> Decision.effects
        |> List.indexed
        |> List.fold
            (fun result effect -> result |> Result.bind (fun current -> apply event state current effect))
            (Ok(state, []))
        |> Result.map (fun (next, reversed) -> next, List.rev reversed)

    let validate limits state event capabilities decision =
        validateLimits limits state
        |> Result.bind (fun () -> validateCapabilities capabilities decision)
        |> Result.bind (fun () -> applyAll event state decision)
        |> Result.bind (fun (next, effects) ->
            validateLimits limits next
            |> Result.map (fun () ->
                { eventValue = AgentEvent.id event
                  nextViewsValue = next
                  effectsValue = effects }))
