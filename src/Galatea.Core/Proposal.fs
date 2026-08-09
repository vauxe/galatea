namespace Galatea.Core

[<RequireQualifiedAccess>]
type ProposalItemNameError =
    | InvalidText of ContentError
    | Blank

[<Struct>]
type ProposalItemName = private ProposalItemName of NonBlankText

module ProposalItemName =
    let maximumUtf8Bytes = 64L

    let tryCreate value =
        match ExactText.tryCreate maximumUtf8Bytes value with
        | Error error -> Error(ProposalItemNameError.InvalidText error)
        | Ok text ->
            match NonBlankText.tryCreate text with
            | Error NonBlankTextError.Blank -> Error ProposalItemNameError.Blank
            | Ok nonBlank -> Ok(ProposalItemName nonBlank)

    let value (ProposalItemName value) =
        value |> NonBlankText.text |> ExactText.value

type ToolContractKey =
    private
        { nameValue: NonBlankText
          digestValue: ContentDigest }

module ToolContractKey =
    let create name digest =
        { nameValue = name
          digestValue = digest }

    let name contract = contract.nameValue
    let digest contract = contract.digestValue

type ToolRequest =
    private
        { contractValue: ToolContractKey
          inputValue: StateContent }

module ToolRequest =
    let create contract input =
        { contractValue = contract
          inputValue = input }

    let contract request = request.contractValue
    let input request = request.inputValue

[<RequireQualifiedAccess>]
type ActionIntent =
    | Reply of StateContent
    | InternalContinuation of StateContent
    | ToolCall of ToolRequest

[<RequireQualifiedAccess>]
type ActionCapability =
    | Reply
    | InternalContinuation
    | Tool of ToolContractKey

[<RequireQualifiedAccess>]
type ActionCapabilitiesError =
    | InvalidLimit
    | LimitExceeded
    | Duplicate of ActionCapability

type ActionCapabilities = private ActionCapabilities of Map<ActionCapability, unit>

module ActionCapabilities =
    let tryCreate maximumCapabilities capabilities =
        if maximumCapabilities < 0 then
            Error ActionCapabilitiesError.InvalidLimit
        else
            BoundedMap.collect
                maximumCapabilities
                id
                (fun _ -> ())
                ActionCapabilitiesError.LimitExceeded
                ActionCapabilitiesError.Duplicate
                capabilities
            |> Result.map ActionCapabilities

    let contains capability (ActionCapabilities capabilities) = Map.containsKey capability capabilities

    let values (ActionCapabilities capabilities) =
        capabilities |> Map.toList |> List.map fst

type NamedStateChange =
    private
        { nameValue: ProposalItemName
          changeValue: StateChange }

module NamedStateChange =
    let create name change =
        { nameValue = name
          changeValue = change }

    let name change = change.nameValue
    let change change = change.changeValue

[<RequireQualifiedAccess>]
type StateMutationTarget =
    | Profile
    | Goal of GoalId
    | Memory of MemoryItemId
    | History of HistoryId

type ProposalLimits =
    { maxStateChanges: int
      maxActions: int }

[<RequireQualifiedAccess>]
type ProposalLimit =
    | StateChanges
    | Actions

[<RequireQualifiedAccess>]
type ProposalError =
    | InvalidLimit of ProposalLimit
    | LimitExceeded of ProposalLimit
    | DuplicateName of ProposalItemName
    | DuplicateMutation of StateMutationTarget
    | MultipleReplies
    | MultipleInternalContinuations

type Proposal =
    private
        { stateChangesValue: NamedStateChange list
          actionsValue: ActionIntent list }

module Proposal =
    let private mutationTargets change =
        match NamedStateChange.change change with
        | StateChange.ReplaceProfile _ -> [ StateMutationTarget.Profile ]
        | StateChange.CreateGoal _
        | StateChange.CreateMemory _ -> []
        | StateChange.ReviseGoal(goalId, _, _)
        | StateChange.ChangeGoalStatus(goalId, _, _) -> [ StateMutationTarget.Goal goalId ]
        | StateChange.ReviseMemory(memoryId, _, _)
        | StateChange.SetMemoryPin(memoryId, _, _)
        | StateChange.RetireMemory(memoryId, _) -> [ StateMutationTarget.Memory memoryId ]
        | StateChange.RetireHistoryDetail retention ->
            retention
            |> RetentionChange.history
            |> List.map (HistoryRetention.id >> StateMutationTarget.History)

    let rec private addMutationTargets seen =
        function
        | [] -> Ok seen
        | target :: _ when Set.contains target seen -> Error(ProposalError.DuplicateMutation target)
        | target :: tail -> addMutationTargets (Set.add target seen) tail

    let rec private validateStateChanges remaining names targets =
        function
        | [] -> Ok()
        | _ when remaining = 0 -> Error(ProposalError.LimitExceeded ProposalLimit.StateChanges)
        | head :: _ when Set.contains (NamedStateChange.name head) names ->
            Error(ProposalError.DuplicateName(NamedStateChange.name head))
        | head :: tail ->
            match addMutationTargets targets (mutationTargets head) with
            | Error error -> Error error
            | Ok nextTargets ->
                validateStateChanges (remaining - 1) (Set.add (NamedStateChange.name head) names) nextTargets tail

    let rec private validateActions remaining replySeen continuationSeen =
        function
        | [] -> Ok()
        | _ when remaining = 0 -> Error(ProposalError.LimitExceeded ProposalLimit.Actions)
        | ActionIntent.Reply _ :: _ when replySeen -> Error ProposalError.MultipleReplies
        | ActionIntent.Reply _ :: tail -> validateActions (remaining - 1) true continuationSeen tail
        | ActionIntent.InternalContinuation _ :: _ when continuationSeen ->
            Error ProposalError.MultipleInternalContinuations
        | ActionIntent.InternalContinuation _ :: tail -> validateActions (remaining - 1) replySeen true tail
        | ActionIntent.ToolCall _ :: tail -> validateActions (remaining - 1) replySeen continuationSeen tail

    let tryCreate limits stateChanges actions =
        if limits.maxStateChanges < 0 then
            Error(ProposalError.InvalidLimit ProposalLimit.StateChanges)
        elif limits.maxActions < 0 then
            Error(ProposalError.InvalidLimit ProposalLimit.Actions)
        else
            match validateStateChanges limits.maxStateChanges Set.empty Set.empty stateChanges with
            | Error error -> Error error
            | Ok() ->
                match validateActions limits.maxActions false false actions with
                | Error error -> Error error
                | Ok() ->
                    Ok
                        { stateChangesValue = stateChanges
                          actionsValue = actions }

    let stateChanges proposal = proposal.stateChangesValue
    let actions proposal = proposal.actionsValue
