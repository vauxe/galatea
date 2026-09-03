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

    let private exact field maximumBytes (value: string | null) =
        if maximumBytes <= 0L then
            Error ToolPublicationError.InvalidLimit
        else
            match ExactText.tryCreate maximumBytes value with
            | Error ContentError.MissingText -> Error(ToolPublicationError.Missing field)
            | Error ContentError.InvalidText -> Error(ToolPublicationError.InvalidText field)
            | Error(ContentError.LimitExceeded _) -> Error(ToolPublicationError.TooLarge field)
            | Error(ContentError.InvalidLimit _) -> Error ToolPublicationError.InvalidLimit
            | Error error -> invalidOp (sprintf "ExactText returned an unrelated content error: %A" error)
            | Ok text when System.String.IsNullOrWhiteSpace(ExactText.value text) ->
                Error(ToolPublicationError.Missing field)
            | Ok text -> Ok text

    let tryCreate
        maximumDescriptionBytes
        maximumSchemaBytes
        (name: string | null)
        (description: string | null)
        (inputSchema: string | null)
        =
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
          inputValue: AgentContent }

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
type StateChangeKind =
    | Profile
    | Goal
    | Memory

[<RequireQualifiedAccess>]
type StateChange =
    | ReplaceProfile of content: AgentContent
    | CreateGoal of content: AgentContent
    | ReviseGoal of goalId: GoalId * content: AgentContent
    | ChangeGoalStatus of goalId: GoalId * status: GoalStatus
    | CreateMemory of body: MemoryBody * pin: MemoryPin
    | ReviseMemory of memoryId: MemoryItemId * body: MemoryBody
    | SetMemoryPin of memoryId: MemoryItemId * pin: MemoryPin
    | RetireMemory of memoryId: MemoryItemId

[<RequireQualifiedAccess>]
type Capability =
    | Reply
    | Tool of ToolContractKey
    | Reminder

[<RequireQualifiedAccess>]
type CapabilityCall =
    | Reply of AgentContent
    | Tool of ToolRequest
    | ScheduleReminder of key: ReminderKey * due: ReminderDue * content: AgentContent
    | CancelReminder of ReminderKey

[<RequireQualifiedAccess>]
type DecisionPermission =
    | Change of StateChangeKind
    | Call of Capability
    | Continue

[<RequireQualifiedAccess>]
type DecisionPermissionsError =
    | InvalidLimit
    | LimitExceeded
    | Duplicate of DecisionPermission

type DecisionPermissions = private DecisionPermissions of Set<DecisionPermission>

module DecisionPermissions =

    let tryCreate maximumPermissions permissions =
        if maximumPermissions < 0 then
            Error DecisionPermissionsError.InvalidLimit
        elif List.length permissions > maximumPermissions then
            Error DecisionPermissionsError.LimitExceeded
        else
            let folder result permission =
                match result with
                | Error error -> Error error
                | Ok values when Set.contains permission values -> Error(DecisionPermissionsError.Duplicate permission)
                | Ok values -> Ok(Set.add permission values)

            permissions |> List.fold folder (Ok Set.empty) |> Result.map DecisionPermissions

    let contains permission (DecisionPermissions permissions) = Set.contains permission permissions
    let values (DecisionPermissions permissions) = Set.toList permissions

module StateChange =

    let kind =
        function
        | StateChange.ReplaceProfile _ -> StateChangeKind.Profile
        | StateChange.CreateGoal _
        | StateChange.ReviseGoal _
        | StateChange.ChangeGoalStatus _ -> StateChangeKind.Goal
        | StateChange.CreateMemory _
        | StateChange.ReviseMemory _
        | StateChange.SetMemoryPin _
        | StateChange.RetireMemory _ -> StateChangeKind.Memory

module CapabilityCall =

    let capability =
        function
        | CapabilityCall.Reply _ -> Capability.Reply
        | CapabilityCall.Tool request -> request |> ToolRequest.contract |> Capability.Tool
        | CapabilityCall.ScheduleReminder _
        | CapabilityCall.CancelReminder _ -> Capability.Reminder

type DecisionLimits = { maxActions: int }

[<Struct>]
type Revision = private Revision of int64

[<RequireQualifiedAccess>]
type RevisionError =
    | Negative
    | Exhausted

module Revision =

    let tryCreate value =
        if value < 0L then
            Error RevisionError.Negative
        else
            Ok(Revision value)

    let initial = Revision 0L
    let value (Revision value) = value

    let next (Revision value) =
        if value = System.Int64.MaxValue then
            Error RevisionError.Exhausted
        else
            Ok(Revision(value + 1L))

[<Struct>]
type CapabilityFingerprint = private CapabilityFingerprint of ContentDigest

module CapabilityFingerprint =
    let create digest = CapabilityFingerprint digest
    let digest (CapabilityFingerprint digest) = digest

    let derive material =
        let bytes = Canonical.fields ("galatea-capability" :: material) |> Utf8.encode

        ContentDigest.compute bytes.LongLength bytes
        |> Result.map CapabilityFingerprint
        |> Result.defaultWith (fun error -> invalidOp (sprintf "capability fingerprint failed: %A" error))

[<RequireQualifiedAccess>]
type DecisionBasisError =
    | InvalidLimit
    | TooManyStateValues
    | DuplicateStateValue of StateMutationTarget
    | DuplicateCapability of Capability
    | MissingCapability of Capability
    | UnexpectedCapability of Capability

type DecisionBasis =
    private
        { permissionsValue: DecisionPermissions
          limitsValue: DecisionLimits
          stateRevisionsValue: Map<StateMutationTarget, Revision>
          capabilityFingerprintsValue: Map<Capability, CapabilityFingerprint>
          threadRevisionValue: Revision
          instructionDigestValue: ContentDigest
          resourceDigestValue: ContentDigest }

module DecisionBasis =

    let private collectUnique duplicate values =
        values
        |> List.fold
            (fun result (key, value) ->
                result
                |> Result.bind (fun collected ->
                    if Map.containsKey key collected then
                        Error(duplicate key)
                    else
                        Ok(Map.add key value collected)))
            (Ok Map.empty)

    let tryCreate
        maximumStateValues
        permissions
        limits
        stateRevisions
        capabilityFingerprints
        threadRevision
        instructionDigest
        resourceDigest
        =
        if maximumStateValues < 0 || limits.maxActions < 0 then
            Error DecisionBasisError.InvalidLimit
        elif List.length stateRevisions > maximumStateValues then
            Error DecisionBasisError.TooManyStateValues
        else
            collectUnique DecisionBasisError.DuplicateStateValue stateRevisions
            |> Result.bind (fun revisions ->
                collectUnique DecisionBasisError.DuplicateCapability capabilityFingerprints
                |> Result.bind (fun fingerprints ->
                    let permittedCalls =
                        permissions
                        |> DecisionPermissions.values
                        |> List.choose (function
                            | DecisionPermission.Call capability -> Some capability
                            | _ -> None)
                        |> Set.ofList

                    match
                        permittedCalls
                        |> Seq.tryFind (fun capability -> not (Map.containsKey capability fingerprints))
                    with
                    | Some capability -> Error(DecisionBasisError.MissingCapability capability)
                    | None ->
                        match
                            fingerprints
                            |> Map.toSeq
                            |> Seq.map fst
                            |> Seq.tryFind (fun capability -> not (Set.contains capability permittedCalls))
                        with
                        | Some capability -> Error(DecisionBasisError.UnexpectedCapability capability)
                        | None ->
                            Ok
                                { permissionsValue = permissions
                                  limitsValue = limits
                                  stateRevisionsValue = revisions
                                  capabilityFingerprintsValue = fingerprints
                                  threadRevisionValue = threadRevision
                                  instructionDigestValue = instructionDigest
                                  resourceDigestValue = resourceDigest }))

    let permissions basis = basis.permissionsValue
    let limits basis = basis.limitsValue
    let stateRevisions basis = basis.stateRevisionsValue

    let stateRevision target basis =
        Map.tryFind target basis.stateRevisionsValue

    let capabilityFingerprints basis = basis.capabilityFingerprintsValue

    let capabilityFingerprint capability basis =
        Map.tryFind capability basis.capabilityFingerprintsValue

    let threadRevision basis = basis.threadRevisionValue
    let instructionDigest basis = basis.instructionDigestValue
    let resourceDigest basis = basis.resourceDigestValue

[<RequireQualifiedAccess>]
type DecisionError =
    | InvalidLimit
    | LimitExceeded
    | DuplicateMutation of StateMutationTarget
    | DuplicateReminderKey of ReminderKey
    | MultipleReplies

type Decision =
    private
        { changesValue: StateChange list
          callsValue: CapabilityCall list
          continuationValue: AgentContent option }

module Decision =

    let private mutationTargets =
        function
        | StateChange.ReplaceProfile _ -> [ StateMutationTarget.Profile ]
        | StateChange.CreateGoal _
        | StateChange.CreateMemory _ -> []
        | StateChange.ReviseGoal(goalId, _)
        | StateChange.ChangeGoalStatus(goalId, _) -> [ StateMutationTarget.Goal goalId ]
        | StateChange.ReviseMemory(memoryId, _)
        | StateChange.SetMemoryPin(memoryId, _)
        | StateChange.RetireMemory memoryId -> [ StateMutationTarget.Memory memoryId ]

    let private addTargets seen targets =
        let folder result target =
            match result with
            | Error error -> Error error
            | Ok current when Set.contains target current -> Error(DecisionError.DuplicateMutation target)
            | Ok current -> Ok(Set.add target current)

        List.fold folder (Ok seen) targets

    let tryCreate limits changes calls continuation =
        let actionCount =
            List.length changes
            + List.length calls
            + (if Option.isSome continuation then 1 else 0)

        if limits.maxActions < 0 then
            Error DecisionError.InvalidLimit
        elif actionCount > limits.maxActions then
            Error DecisionError.LimitExceeded
        else
            let validateChange result change =
                result
                |> Result.bind (fun targets -> addTargets targets (mutationTargets change))

            let validateCall result call =
                result
                |> Result.bind (fun (replySeen, reminderKeys) ->
                    match call with
                    | CapabilityCall.Reply _ when replySeen -> Error DecisionError.MultipleReplies
                    | CapabilityCall.Reply _ -> Ok(true, reminderKeys)
                    | CapabilityCall.ScheduleReminder(key, _, _)
                    | CapabilityCall.CancelReminder key when Set.contains key reminderKeys ->
                        Error(DecisionError.DuplicateReminderKey key)
                    | CapabilityCall.ScheduleReminder(key, _, _)
                    | CapabilityCall.CancelReminder key -> Ok(replySeen, Set.add key reminderKeys)
                    | _ -> Ok(replySeen, reminderKeys))

            changes
            |> List.fold validateChange (Ok Set.empty)
            |> Result.bind (fun _ -> calls |> List.fold validateCall (Ok(false, Set.empty)))
            |> Result.map (fun _ ->
                { changesValue = changes
                  callsValue = calls
                  continuationValue = continuation })

    let changes decision = decision.changesValue
    let calls decision = decision.callsValue
    let continuation decision = decision.continuationValue
