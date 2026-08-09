namespace Galatea.Core

open System.Globalization

type RetiredHistoryDetail =
    private
        { idValue: HistoryId
          revisionValue: Revision }

module RetiredHistoryDetail =
    let internal create id revision =
        { idValue = id
          revisionValue = revision }

    let id detail = detail.idValue
    let revision detail = detail.revisionValue

[<RequireQualifiedAccess>]
type AppliedChange =
    | ProfileReplaced of Profile
    | GoalCreated of Goal
    | GoalRevised of Goal
    | GoalStatusChanged of Goal
    | MemoryCreated of Memory
    | MemoryRevised of Memory
    | MemoryPinChanged of Memory
    | MemoryRetired of MemoryItemId * resultingRevision: Revision
    | HistoryDetailRetired of RetiredHistoryDetail list

type AppliedStateChange =
    private
        { nameValue: ProposalItemName
          changeValue: AppliedChange }

module AppliedStateChange =
    let name change = change.nameValue
    let change change = change.changeValue

type ValidatedAction =
    private
        { idValue: ActionId
          threadValue: ThreadId
          orderValue: int
          intentValue: ActionIntent }

module ValidatedAction =
    let id action = action.idValue
    let thread action = action.threadValue
    let order action = action.orderValue
    let intent action = action.intentValue

type ValidatedTransition =
    private
        { eventValue: EventId
          nextViewsValue: CurrentViews
          changesValue: AppliedStateChange list
          actionsValue: ValidatedAction list }

module ValidatedTransition =
    let event transition = transition.eventValue
    let nextViews transition = transition.nextViewsValue
    let changes transition = transition.changesValue
    let actions transition = transition.actionsValue

[<RequireQualifiedAccess>]
type TransitionError =
    | InvalidCurrentViewLimit of CurrentViewCollection
    | CurrentViewLimitExceeded of CurrentViewCollection
    | IncompleteReadSet of ContextCurrentRef
    | StaleRead of target: ContextCurrentRef * recordedRevision: Revision * currentRevision: Revision option
    | BlindMutation of ContextCurrentRef
    | ExpectedRevisionMismatch of target: ContextCurrentRef * recordedRevision: Revision * expectedRevision: Revision
    | UnavailableAction of ActionCapability
    | RevisionExhausted of CurrentStateRef
    | IdentityCollision of StateMutationTarget
    | IdentityFailure of IdentityError

module Transition =
    let private semanticRevision state =
        function
        | CurrentStateRef.Profile -> state |> CurrentViews.profile |> Profile.revision |> Some
        | CurrentStateRef.Goal id -> state |> CurrentViews.findGoal id |> Option.map Goal.revision
        | CurrentStateRef.Memory id -> state |> CurrentViews.findMemory id |> Option.map Memory.revision
        | CurrentStateRef.History _ -> None

    let private currentRevision state currentReads target =
        match target with
        | ContextCurrentRef.State(CurrentStateRef.History _) -> ContextReadSet.tryFind target currentReads
        | ContextCurrentRef.State stateTarget -> semanticRevision state stateTarget
        | ContextCurrentRef.Thread _
        | ContextCurrentRef.Capabilities _
        | ContextCurrentRef.Required _ -> ContextReadSet.tryFind target currentReads

    let private validateReads state currentReads recordedReads =
        let rec validate =
            function
            | [] -> Ok()
            | (target, recordedRevision) :: tail ->
                match currentRevision state currentReads target with
                | Some current when current = recordedRevision -> validate tail
                | current -> Error(TransitionError.StaleRead(target, recordedRevision, current))

        recordedReads |> ContextReadSet.values |> validate

    let private validateRequiredReads state event reads =
        let profile = ContextCurrentRef.State CurrentStateRef.Profile

        if ContextReadSet.tryFind profile reads |> Option.isNone then
            Error(TransitionError.IncompleteReadSet profile)
        else
            let rec validateGoals =
                function
                | [] -> Ok()
                | (id, _) :: _ when
                    ContextReadSet.tryFind (ContextCurrentRef.State(CurrentStateRef.Goal id)) reads
                    |> Option.isNone
                    ->
                    Error(TransitionError.IncompleteReadSet(ContextCurrentRef.State(CurrentStateRef.Goal id)))
                | _ :: tail -> validateGoals tail

            match state.goalValues |> Map.toList |> validateGoals with
            | Error error -> Error error
            | Ok() ->
                let thread = ContextCurrentRef.Thread(AgentEvent.thread event)

                if ContextReadSet.tryFind thread reads |> Option.isNone then
                    Error(TransitionError.IncompleteReadSet thread)
                else
                    let capabilities = ContextCurrentRef.Capabilities(AgentEvent.thread event)

                    if ContextReadSet.tryFind capabilities reads |> Option.isNone then
                        Error(TransitionError.IncompleteReadSet capabilities)
                    else
                        Ok()

    let private expectedMutations =
        function
        | StateChange.ReplaceProfile(expected, _) -> [ ContextCurrentRef.State CurrentStateRef.Profile, expected ]
        | StateChange.ReviseGoal(id, expected, _)
        | StateChange.ChangeGoalStatus(id, expected, _) ->
            [ ContextCurrentRef.State(CurrentStateRef.Goal id), expected ]
        | StateChange.ReviseMemory(id, expected, _)
        | StateChange.SetMemoryPin(id, expected, _)
        | StateChange.RetireMemory(id, expected) -> [ ContextCurrentRef.State(CurrentStateRef.Memory id), expected ]
        | StateChange.RetireHistoryDetail retention ->
            retention
            |> RetentionChange.history
            |> List.map (fun target ->
                ContextCurrentRef.State(CurrentStateRef.History(HistoryRetention.id target)),
                HistoryRetention.expectedRevision target)
        | StateChange.CreateGoal _
        | StateChange.CreateMemory _ -> []

    let private validateMutations reads proposal =
        let rec validateExpected =
            function
            | [] -> Ok()
            | (target, expected) :: tail ->
                match ContextReadSet.tryFind target reads with
                | None -> Error(TransitionError.BlindMutation target)
                | Some recorded when recorded <> expected ->
                    Error(TransitionError.ExpectedRevisionMismatch(target, recorded, expected))
                | Some _ -> validateExpected tail

        proposal
        |> Proposal.stateChanges
        |> List.collect (NamedStateChange.change >> expectedMutations)
        |> validateExpected

    let private validateActions capabilities proposal =
        let requiredCapability =
            function
            | ActionIntent.Reply _ -> ActionCapability.Reply
            | ActionIntent.InternalContinuation _ -> ActionCapability.InternalContinuation
            | ActionIntent.ToolCall request -> request |> ToolRequest.contract |> ActionCapability.Tool

        let rec validate =
            function
            | [] -> Ok()
            | head :: _ when not (ActionCapabilities.contains (requiredCapability head) capabilities) ->
                Error(TransitionError.UnavailableAction(requiredCapability head))
            | _ :: tail -> validate tail

        proposal |> Proposal.actions |> validate

    let private nextRevision target revision =
        revision
        |> Revision.next
        |> Result.mapError (fun RevisionAdvanceError.Exhausted -> TransitionError.RevisionExhausted target)

    let private deriveGoalId eventId localName =
        GoalId.derive [ EventId.toText eventId; ProposalItemName.value localName ]
        |> Result.mapError TransitionError.IdentityFailure

    let private deriveMemoryId eventId localName =
        MemoryItemId.derive [ EventId.toText eventId; ProposalItemName.value localName ]
        |> Result.mapError TransitionError.IdentityFailure

    let private addApplied name change state applied =
        state,
        { nameValue = name
          changeValue = change }
        :: applied

    let private applyChange eventId initialState (state, applied) named =
        let localName = NamedStateChange.name named

        match NamedStateChange.change named with
        | StateChange.ReplaceProfile(_, content) ->
            let current = CurrentViews.profile state

            nextRevision CurrentStateRef.Profile (Profile.revision current)
            |> Result.map (fun revision ->
                let profile = Profile.create revision content

                addApplied
                    localName
                    (AppliedChange.ProfileReplaced profile)
                    { state with profileValue = profile }
                    applied)
        | StateChange.CreateGoal content ->
            deriveGoalId eventId localName
            |> Result.bind (fun id ->
                if
                    Map.containsKey id initialState.goalValues
                    || Map.containsKey id state.goalValues
                then
                    Error(TransitionError.IdentityCollision(StateMutationTarget.Goal id))
                else
                    let goal = Goal.create id Revision.initial content GoalStatus.Active

                    Ok(
                        addApplied
                            localName
                            (AppliedChange.GoalCreated goal)
                            { state with
                                goalValues = Map.add id goal state.goalValues }
                            applied
                    ))
        | StateChange.ReviseGoal(id, _, content) ->
            let current = Map.find id state.goalValues

            nextRevision (CurrentStateRef.Goal id) (Goal.revision current)
            |> Result.map (fun revision ->
                let goal = Goal.create id revision content (Goal.status current)

                addApplied
                    localName
                    (AppliedChange.GoalRevised goal)
                    { state with
                        goalValues = Map.add id goal state.goalValues }
                    applied)
        | StateChange.ChangeGoalStatus(id, _, status) ->
            let current = Map.find id state.goalValues

            nextRevision (CurrentStateRef.Goal id) (Goal.revision current)
            |> Result.map (fun revision ->
                let goal = Goal.create id revision (Goal.content current) status

                addApplied
                    localName
                    (AppliedChange.GoalStatusChanged goal)
                    { state with
                        goalValues = Map.add id goal state.goalValues }
                    applied)
        | StateChange.CreateMemory(body, pin) ->
            deriveMemoryId eventId localName
            |> Result.bind (fun id ->
                if
                    Map.containsKey id initialState.memoryValues
                    || Map.containsKey id state.memoryValues
                then
                    Error(TransitionError.IdentityCollision(StateMutationTarget.Memory id))
                else
                    let memory = Memory.create id Revision.initial body pin

                    Ok(
                        addApplied
                            localName
                            (AppliedChange.MemoryCreated memory)
                            { state with
                                memoryValues = Map.add id memory state.memoryValues }
                            applied
                    ))
        | StateChange.ReviseMemory(id, _, body) ->
            let current = Map.find id state.memoryValues

            nextRevision (CurrentStateRef.Memory id) (Memory.revision current)
            |> Result.map (fun revision ->
                let memory = Memory.create id revision body (Memory.pin current)

                addApplied
                    localName
                    (AppliedChange.MemoryRevised memory)
                    { state with
                        memoryValues = Map.add id memory state.memoryValues }
                    applied)
        | StateChange.SetMemoryPin(id, _, pin) ->
            let current = Map.find id state.memoryValues

            nextRevision (CurrentStateRef.Memory id) (Memory.revision current)
            |> Result.map (fun revision ->
                let memory = Memory.create id revision (Memory.body current) pin

                addApplied
                    localName
                    (AppliedChange.MemoryPinChanged memory)
                    { state with
                        memoryValues = Map.add id memory state.memoryValues }
                    applied)
        | StateChange.RetireMemory(id, _) ->
            let current = Map.find id state.memoryValues

            nextRevision (CurrentStateRef.Memory id) (Memory.revision current)
            |> Result.map (fun revision ->
                addApplied
                    localName
                    (AppliedChange.MemoryRetired(id, revision))
                    { state with
                        memoryValues = Map.remove id state.memoryValues }
                    applied)
        | StateChange.RetireHistoryDetail retention ->
            let rec advance retired =
                function
                | [] -> Ok(List.rev retired)
                | target :: tail ->
                    let id = HistoryRetention.id target

                    nextRevision (CurrentStateRef.History id) (HistoryRetention.expectedRevision target)
                    |> Result.bind (fun revision -> advance (RetiredHistoryDetail.create id revision :: retired) tail)

            retention
            |> RetentionChange.history
            |> advance []
            |> Result.map (fun retired ->
                addApplied localName (AppliedChange.HistoryDetailRetired retired) state applied)

    let private applyChanges eventId state proposal =
        let rec apply current =
            function
            | [] -> Ok current
            | head :: tail ->
                match applyChange eventId state current head with
                | Error error -> Error error
                | Ok next -> apply next tail

        proposal
        |> Proposal.stateChanges
        |> apply (state, [])
        |> Result.map (fun (nextViews, reversed) -> nextViews, List.rev reversed)

    let private validateProjectedState limits state proposal =
        let rec count goalCreates memoryCreates memoryRetirements =
            function
            | [] -> goalCreates, memoryCreates, memoryRetirements
            | head :: tail ->
                match NamedStateChange.change head with
                | StateChange.CreateGoal _ -> count (goalCreates + 1L) memoryCreates memoryRetirements tail
                | StateChange.CreateMemory _ -> count goalCreates (memoryCreates + 1L) memoryRetirements tail
                | StateChange.RetireMemory _ -> count goalCreates memoryCreates (memoryRetirements + 1L) tail
                | StateChange.ReplaceProfile _
                | StateChange.ReviseGoal _
                | StateChange.ChangeGoalStatus _
                | StateChange.ReviseMemory _
                | StateChange.SetMemoryPin _
                | StateChange.RetireHistoryDetail _ -> count goalCreates memoryCreates memoryRetirements tail

        let goalCreates, memoryCreates, memoryRetirements =
            proposal |> Proposal.stateChanges |> count 0L 0L 0L

        let resultingGoals = int64 (Map.count state.goalValues) + goalCreates

        let resultingMemories =
            int64 (Map.count state.memoryValues) + memoryCreates - memoryRetirements

        if resultingGoals > int64 limits.maxGoals then
            Error(TransitionError.CurrentViewLimitExceeded CurrentViewCollection.Goals)
        elif resultingMemories > int64 limits.maxMemoryItems then
            Error(TransitionError.CurrentViewLimitExceeded CurrentViewCollection.MemoryItems)
        else
            Ok()

    let private commitActions event proposal =
        let eventId = AgentEvent.id event
        let threadId = AgentEvent.thread event

        let rec commit (order: int) committed =
            function
            | [] -> Ok(List.rev committed)
            | intent :: tail ->
                ActionId.derive [ EventId.toText eventId; order.ToString(CultureInfo.InvariantCulture) ]
                |> Result.mapError TransitionError.IdentityFailure
                |> Result.bind (fun id ->
                    commit
                        (order + 1)
                        ({ idValue = id
                           threadValue = threadId
                           orderValue = order
                           intentValue = intent }
                         :: committed)
                        tail)

        proposal |> Proposal.actions |> commit 0 []

    let private validateStateLimits limits state =
        if limits.maxGoals < 0 then
            Error(TransitionError.InvalidCurrentViewLimit CurrentViewCollection.Goals)
        elif limits.maxMemoryItems < 0 then
            Error(TransitionError.InvalidCurrentViewLimit CurrentViewCollection.MemoryItems)
        elif Map.count state.goalValues > limits.maxGoals then
            Error(TransitionError.CurrentViewLimitExceeded CurrentViewCollection.Goals)
        elif Map.count state.memoryValues > limits.maxMemoryItems then
            Error(TransitionError.CurrentViewLimitExceeded CurrentViewCollection.MemoryItems)
        else
            Ok()

    let validate limits state currentReads event recordedReads capabilities proposal =
        match validateStateLimits limits state with
        | Error error -> Error error
        | Ok() ->
            match validateRequiredReads state event recordedReads with
            | Error error -> Error error
            | Ok() ->
                match validateReads state currentReads recordedReads with
                | Error error -> Error error
                | Ok() ->
                    match validateMutations recordedReads proposal with
                    | Error error -> Error error
                    | Ok() ->
                        match validateActions capabilities proposal with
                        | Error error -> Error error
                        | Ok() ->
                            match validateProjectedState limits state proposal with
                            | Error error -> Error error
                            | Ok() ->
                                match applyChanges (AgentEvent.id event) state proposal with
                                | Error error -> Error error
                                | Ok(nextViews, changes) ->
                                    commitActions event proposal
                                    |> Result.map (fun actions ->
                                        { eventValue = AgentEvent.id event
                                          nextViewsValue = nextViews
                                          changesValue = changes
                                          actionsValue = actions })
