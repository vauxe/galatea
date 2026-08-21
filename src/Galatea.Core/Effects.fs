namespace Galatea.Core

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

[<RequireQualifiedAccess>]
type ToolPublicationField =
    | Name
    | Description
    | InputSchema

[<RequireQualifiedAccess>]
type ToolPublicationError =
    | Missing of ToolPublicationField
    | InvalidText of ToolPublicationField
    | TooLarge of ToolPublicationField
    | InvalidLimit

type ToolPublication =
    private
        { contractValue: ToolContractKey
          descriptionValue: ExactText
          inputSchemaValue: ExactText }

module ToolPublication =

    let private exact field maximumBytes value =
        if maximumBytes <= 0L then
            Error ToolPublicationError.InvalidLimit
        else
            match ExactText.tryCreate maximumBytes value with
            | Error ContentError.InvalidText -> Error(ToolPublicationError.InvalidText field)
            | Error _ -> Error(ToolPublicationError.TooLarge field)
            | Ok text when System.String.IsNullOrWhiteSpace(ExactText.value text) ->
                Error(ToolPublicationError.Missing field)
            | Ok text -> Ok text

    let tryCreate maximumDescriptionBytes maximumSchemaBytes name description inputSchema =
        match
            exact ToolPublicationField.Name 256L name,
            exact ToolPublicationField.Description maximumDescriptionBytes description,
            exact ToolPublicationField.InputSchema maximumSchemaBytes inputSchema
        with
        | Ok nameText, Ok descriptionText, Ok schemaText ->
            let nonBlankName =
                NonBlankText.tryCreate nameText
                |> Result.defaultWith (fun error -> invalidOp (sprintf "validated tool name became blank: %A" error))

            let bytes =
                Canonical.fields
                    [ "galatea-tool-contract"
                      ExactText.value nameText
                      ExactText.value descriptionText
                      ExactText.value schemaText ]
                |> Utf8.encode

            ContentDigest.compute bytes.LongLength bytes
            |> Result.map (fun digest ->
                { contractValue = ToolContractKey.create nonBlankName digest
                  descriptionValue = descriptionText
                  inputSchemaValue = schemaText })
            |> Result.mapError (fun _ -> ToolPublicationError.TooLarge ToolPublicationField.InputSchema)
        | Error error, _, _
        | _, Error error, _
        | _, _, Error error -> Error error

    let contract publication = publication.contractValue
    let description publication = publication.descriptionValue
    let inputSchema publication = publication.inputSchemaValue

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
type StateMutationTarget =
    | Profile
    | Goal of GoalId
    | Memory of MemoryItemId

[<RequireQualifiedAccess>]
type Effect =
    | ReplaceProfile of content: StateContent
    | CreateGoal of content: StateContent
    | ReviseGoal of goalId: GoalId * content: StateContent
    | ChangeGoalStatus of goalId: GoalId * status: GoalStatus
    | CreateMemory of body: MemoryBody * pin: MemoryPin
    | ReviseMemory of memoryId: MemoryItemId * body: MemoryBody
    | SetMemoryPin of memoryId: MemoryItemId * pin: MemoryPin
    | RetireMemory of memoryId: MemoryItemId
    | Reply of StateContent
    | CallTool of ToolRequest
    | ScheduleReminder of schedule: ReminderScheduleRequest * content: StateContent
    | CancelReminder of ReminderId
    | Continue of StateContent

[<RequireQualifiedAccess>]
type EffectCapability =
    | State
    | Reply
    | Tool of ToolContractKey
    | Reminder
    | Continue

[<RequireQualifiedAccess>]
type EffectCapabilitiesError =
    | InvalidLimit
    | LimitExceeded
    | Duplicate of EffectCapability

type EffectCapabilities = private EffectCapabilities of Set<EffectCapability>

module EffectCapabilities =

    let tryCreate maximumCapabilities capabilities =
        if maximumCapabilities < 0 then
            Error EffectCapabilitiesError.InvalidLimit
        elif List.length capabilities > maximumCapabilities then
            Error EffectCapabilitiesError.LimitExceeded
        else
            let folder result capability =
                match result with
                | Error error -> Error error
                | Ok values when Set.contains capability values -> Error(EffectCapabilitiesError.Duplicate capability)
                | Ok values -> Ok(Set.add capability values)

            capabilities |> List.fold folder (Ok Set.empty) |> Result.map EffectCapabilities

    let contains capability (EffectCapabilities capabilities) = Set.contains capability capabilities
    let values (EffectCapabilities capabilities) = Set.toList capabilities

module Effect =

    let capability =
        function
        | Effect.ReplaceProfile _
        | Effect.CreateGoal _
        | Effect.ReviseGoal _
        | Effect.ChangeGoalStatus _
        | Effect.CreateMemory _
        | Effect.ReviseMemory _
        | Effect.SetMemoryPin _
        | Effect.RetireMemory _ -> EffectCapability.State
        | Effect.Reply _ -> EffectCapability.Reply
        | Effect.CallTool request -> request |> ToolRequest.contract |> EffectCapability.Tool
        | Effect.ScheduleReminder _
        | Effect.CancelReminder _ -> EffectCapability.Reminder
        | Effect.Continue _ -> EffectCapability.Continue

type DecisionLimits = { maxEffects: int }

[<RequireQualifiedAccess>]
type DecisionError =
    | InvalidLimit
    | LimitExceeded
    | DuplicateMutation of StateMutationTarget
    | MultipleReplies
    | MultipleContinuations

type Decision = private Decision of Effect list

module Decision =

    let private mutationTargets =
        function
        | Effect.ReplaceProfile _ -> [ StateMutationTarget.Profile ]
        | Effect.CreateGoal _
        | Effect.CreateMemory _ -> []
        | Effect.ReviseGoal(goalId, _)
        | Effect.ChangeGoalStatus(goalId, _) -> [ StateMutationTarget.Goal goalId ]
        | Effect.ReviseMemory(memoryId, _)
        | Effect.SetMemoryPin(memoryId, _)
        | Effect.RetireMemory memoryId -> [ StateMutationTarget.Memory memoryId ]
        | Effect.Reply _
        | Effect.CallTool _
        | Effect.ScheduleReminder _
        | Effect.CancelReminder _
        | Effect.Continue _ -> []

    let private addTargets seen targets =
        let folder result target =
            match result with
            | Error error -> Error error
            | Ok current when Set.contains target current -> Error(DecisionError.DuplicateMutation target)
            | Ok current -> Ok(Set.add target current)

        List.fold folder (Ok seen) targets

    let tryCreate limits effects =
        if limits.maxEffects < 0 then
            Error DecisionError.InvalidLimit
        elif List.length effects > limits.maxEffects then
            Error DecisionError.LimitExceeded
        else
            let folder result effect =
                match result, effect with
                | Error error, _ -> Error error
                | Ok(_, true, _), Effect.Reply _ -> Error DecisionError.MultipleReplies
                | Ok(_, _, true), Effect.Continue _ -> Error DecisionError.MultipleContinuations
                | Ok(targets, replySeen, continuationSeen), _ ->
                    addTargets targets (mutationTargets effect)
                    |> Result.map (fun nextTargets ->
                        nextTargets,
                        replySeen
                        || (match effect with
                            | Effect.Reply _ -> true
                            | _ -> false),
                        continuationSeen
                        || (match effect with
                            | Effect.Continue _ -> true
                            | _ -> false))

            effects
            |> List.fold folder (Ok(Set.empty, false, false))
            |> Result.map (fun _ -> Decision effects)

    let effects (Decision effects) = effects
