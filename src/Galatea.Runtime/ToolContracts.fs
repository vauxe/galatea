namespace Galatea.Runtime

open System.Threading
open System.Threading.Tasks
open Galatea.Core

[<RequireQualifiedAccess>]
type ToolPublicationLimit =
    | DescriptionBytes
    | SchemaBytes

[<RequireQualifiedAccess>]
type ToolPublicationLimitsError = Invalid of ToolPublicationLimit

type ToolPublicationLimits =
    private
        { maximumDescriptionBytesValue: int64
          maximumSchemaBytesValue: int64 }

module ToolPublicationLimits =

    let tryCreate maximumDescriptionBytes maximumSchemaBytes =
        if maximumDescriptionBytes <= 0L then
            Error(ToolPublicationLimitsError.Invalid ToolPublicationLimit.DescriptionBytes)
        elif maximumSchemaBytes <= 0L then
            Error(ToolPublicationLimitsError.Invalid ToolPublicationLimit.SchemaBytes)
        else
            Ok
                { maximumDescriptionBytesValue = maximumDescriptionBytes
                  maximumSchemaBytesValue = maximumSchemaBytes }

    let internal maximumDescriptionBytes limits = limits.maximumDescriptionBytesValue
    let internal maximumSchemaBytes limits = limits.maximumSchemaBytesValue

[<RequireQualifiedAccess>]
type ToolPublicationField =
    | Name
    | Description
    | Schema

[<RequireQualifiedAccess>]
type ToolPublicationError =
    | Missing of ToolPublicationField
    | InvalidText of ToolPublicationField
    | TooLarge of ToolPublicationField

type ToolPublication =
    private
        { contractValue: ToolContractKey
          descriptionValue: ExactText
          inputSchemaValue: ExactText }

module ToolPublication =

    let private exact field maximumBytes value =
        match ExactText.tryCreate maximumBytes value with
        | Error ContentError.InvalidText -> Error(ToolPublicationError.InvalidText field)
        | Error _ -> Error(ToolPublicationError.TooLarge field)
        | Ok text when System.String.IsNullOrWhiteSpace(ExactText.value text) ->
            Error(ToolPublicationError.Missing field)
        | Ok text -> Ok text

    let tryCreate limits name description inputSchema =
        match
            exact ToolPublicationField.Name 256L name,
            exact ToolPublicationField.Description (ToolPublicationLimits.maximumDescriptionBytes limits) description,
            exact ToolPublicationField.Schema (ToolPublicationLimits.maximumSchemaBytes limits) inputSchema
        with
        | Ok nameText, Ok descriptionText, Ok schemaText ->
            let nonBlankName =
                NonBlankText.tryCreate nameText
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "validated tool name became blank: %A" failure))

            let material =
                Canonical.fields
                    [ "galatea-tool-contract-v1"
                      ExactText.value nameText
                      ExactText.value descriptionText
                      ExactText.value schemaText ]

            let digest =
                material
                |> Utf8.encode
                |> Codec.digest
                |> ContentDigest.tryParse
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not derive tool contract digest: %A" failure))

            Ok
                { contractValue = ToolContractKey.create nonBlankName digest
                  descriptionValue = descriptionText
                  inputSchemaValue = schemaText }
        | Error failure, _, _
        | _, Error failure, _
        | _, _, Error failure -> Error failure

    let contract publication = publication.contractValue
    let description publication = publication.descriptionValue
    let inputSchema publication = publication.inputSchemaValue

[<RequireQualifiedAccess>]
type ToolPolicyError =
    | ResultCapacityRequired
    | UnsafeRepeatRecovery

type ToolPolicy =
    private
        { effectValue: ActionEffectKind
          bindingValue: ActionBinding
          repeatabilityValue: Repeatability
          conflictsValue: ConflictScope
          recoveryValue: RecoveryRule
          limitsValue: ActionAttemptLimits
          resourcesValue: ActionResourceLimits
          reservationValue: ActionReservation
          notificationRuleValue: StateContent option }

module ToolPolicy =

    let tryCreate effect binding repeatability conflicts recovery limits resources reservation notificationRule =
        if ActionAttemptLimits.maximumResultBytes limits <= 0L then
            Error ToolPolicyError.ResultCapacityRequired
        elif
            recovery = RecoveryRule.ReconcileOrRepeat
            && Repeatability.kind repeatability = RepeatabilityKind.Unsafe
        then
            Error ToolPolicyError.UnsafeRepeatRecovery
        else
            Ok
                { effectValue = effect
                  bindingValue = binding
                  repeatabilityValue = repeatability
                  conflictsValue = conflicts
                  recoveryValue = recovery
                  limitsValue = limits
                  resourcesValue = resources
                  reservationValue = reservation
                  notificationRuleValue = notificationRule }

    let effect policy = policy.effectValue
    let binding policy = policy.bindingValue
    let repeatability policy = policy.repeatabilityValue
    let conflicts policy = policy.conflictsValue
    let recovery policy = policy.recoveryValue
    let limits policy = policy.limitsValue
    let resources policy = policy.resourcesValue
    let reservation policy = policy.reservationValue
    let notificationRule policy = policy.notificationRuleValue

    let attemptSpec authorizedAt policy =
        { binding = policy.bindingValue
          effect = policy.effectValue
          repeatability = policy.repeatabilityValue
          conflicts = policy.conflictsValue
          recovery = policy.recoveryValue
          limits = policy.limitsValue
          resources = policy.resourcesValue
          reservation = policy.reservationValue
          notificationRule = policy.notificationRuleValue
          authorizedAt = authorizedAt }

type ToolContract =
    private
        { keyValue: ToolContractKey
          policyValue: ToolPolicy }

module ToolContract =

    let create key policy =
        { keyValue = key; policyValue = policy }

    let key contract = contract.keyValue
    let policy contract = contract.policyValue

type ToolInvocationRequest =
    private
        { attemptValue: ActionAttempt
          inputValue: StateContent }

module ToolInvocationRequest =

    let internal create attempt =
        { attemptValue = attempt
          inputValue = ActionAttempt.request attempt }

    let attempt request = request.attemptValue
    let input request = request.inputValue

[<RequireQualifiedAccess>]
type ToolInvocation =
    | Completed of result: StateContent * usage: ResourceUsage option
    | ReturnedOpen of result: StateContent * runningHandle: StateContent option * usage: ResourceUsage option
    | Refused of result: StateContent * usage: ResourceUsage option
    | Uncertain of result: StateContent * usage: ResourceUsage option

type PreparedToolInvocation = ToolInvocationRequest -> CancellationToken -> Task<ToolInvocation>

type ToolRecoveryRequest =
    private
        { attemptValue: ActionAttempt
          runningHandleValue: StateContent option }

module ToolRecoveryRequest =

    let internal create attempt runningHandle =
        { attemptValue = attempt
          runningHandleValue = runningHandle }

    let attempt request = request.attemptValue
    let runningHandle request = request.runningHandleValue

[<RequireQualifiedAccess>]
type ToolReconciliation =
    | ProvenStopped of evidence: StateContent * usage: ResourceUsage option
    | StillRunning of evidence: StateContent option * usage: ResourceUsage option
    | StillUnknown of evidence: StateContent option * usage: ResourceUsage option

type ToolAdapter =
    private
        { implementationValue: ContentDigest
          requestConflictsValue: StateContent -> ConflictScope option
          prepareValue: StateContent -> Result<PreparedToolInvocation, StateContent>
          reconcileValue: ToolRecoveryRequest -> CancellationToken -> Task<ToolReconciliation> }

module ToolAdapter =

    let create implementation prepare reconcile =
        { implementationValue = implementation
          requestConflictsValue = fun _ -> None
          prepareValue = prepare
          reconcileValue = reconcile }

    let createWithRequestConflicts implementation requestConflicts prepare reconcile =
        { implementationValue = implementation
          requestConflictsValue = requestConflicts >> Some
          prepareValue = prepare
          reconcileValue = reconcile }

    let implementation adapter = adapter.implementationValue
    let internal requestConflicts input adapter = adapter.requestConflictsValue input
    let internal prepare input adapter = adapter.prepareValue input

    let internal reconcile request cancellation adapter =
        adapter.reconcileValue request cancellation

[<RequireQualifiedAccess>]
type ToolBindingError = ImplementationMismatch

type ToolBinding =
    private
        { contractValue: ToolContract
          adapterValue: ToolAdapter }

module ToolBinding =

    let tryCreate contract adapter =
        let expected =
            contract
            |> ToolContract.policy
            |> ToolPolicy.binding
            |> ActionBinding.implementation

        if ToolAdapter.implementation adapter <> expected then
            Error ToolBindingError.ImplementationMismatch
        else
            Ok
                { contractValue = contract
                  adapterValue = adapter }

    let contract binding = binding.contractValue
    let internal adapter binding = binding.adapterValue

type CommittedToolAction =
    private
        { actionValue: ActionId
          contractValue: ToolContractKey
          inputValue: StateContent }

module CommittedToolAction =

    let internal create action contract input =
        { actionValue = action
          contractValue = contract
          inputValue = input }

    let action value = value.actionValue
    let contract value = value.contractValue
    let input value = value.inputValue
