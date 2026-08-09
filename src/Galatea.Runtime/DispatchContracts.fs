namespace Galatea.Runtime

open System
open Galatea.Core

[<RequireQualifiedAccess>]
type DispatcherOwnerError =
    | Missing
    | InvalidText
    | TooLarge

type DispatcherOwner = private DispatcherOwner of string

module DispatcherOwner =

    let tryCreate value =
        if String.IsNullOrWhiteSpace value then
            Error DispatcherOwnerError.Missing
        else
            match ExactText.tryCreate 256L value with
            | Ok _ -> Ok(DispatcherOwner value)
            | Error ContentError.InvalidText -> Error DispatcherOwnerError.InvalidText
            | Error _ -> Error DispatcherOwnerError.TooLarge

    let text (DispatcherOwner value) = value

[<RequireQualifiedAccess>]
type DispatcherLeaseStatus =
    | Active
    | Fencing
    | Fenced

[<RequireQualifiedAccess>]
type DispatcherStoreStatus =
    | Vacant
    | Active
    | Fenced

[<RequireQualifiedAccess>]
type DispatcherFailure =
    | AcquisitionCanceled
    | GenerationExhausted
    | NotActive
    | AuthorizationMismatch
    | CorruptStore of message: string
    | StorageFailure of message: string

type DispatcherError =
    { databasePath: string
      reason: DispatcherFailure }

type DispatcherSnapshot =
    private
        { generationValue: int64
          ownerValue: DispatcherOwner option
          statusValue: DispatcherStoreStatus }

module DispatcherSnapshot =

    let internal create generation owner status =
        { generationValue = generation
          ownerValue = owner
          statusValue = status }

    let generation snapshot = snapshot.generationValue
    let owner snapshot = snapshot.ownerValue
    let status snapshot = snapshot.statusValue

[<RequireQualifiedAccess>]
type RestrictionDecision =
    | Allowed
    | Revoked

type RestrictionSnapshot =
    private
        { authorityValue: string
          revisionValue: int64
          decisionValue: RestrictionDecision
          policyDigestValue: ContentDigest
          changedAtValue: Instant }

module RestrictionSnapshot =

    let internal create authority revision decision policyDigest changedAt =
        { authorityValue = authority
          revisionValue = revision
          decisionValue = decision
          policyDigestValue = policyDigest
          changedAtValue = changedAt }

    let authority snapshot = snapshot.authorityValue
    let revision snapshot = snapshot.revisionValue
    let decision snapshot = snapshot.decisionValue
    let policyDigest snapshot = snapshot.policyDigestValue
    let changedAt snapshot = snapshot.changedAtValue

type DispatchAuthorization =
    private
        { agentValue: AgentId
          dispatcherOwnerValue: DispatcherOwner
          dispatcherGenerationValue: int64
          authorityValue: string
          restrictionRevisionValue: int64
          restrictionDigestValue: ContentDigest }

module DispatchAuthorization =

    let internal create agent owner generation authority restrictionRevision restrictionDigest =
        { agentValue = agent
          dispatcherOwnerValue = owner
          dispatcherGenerationValue = generation
          authorityValue = authority
          restrictionRevisionValue = restrictionRevision
          restrictionDigestValue = restrictionDigest }

    let internal agent authorization = authorization.agentValue
    let dispatcherOwner authorization = authorization.dispatcherOwnerValue
    let dispatcherGeneration authorization = authorization.dispatcherGenerationValue
    let authority authorization = authorization.authorityValue
    let restrictionRevision authorization = authorization.restrictionRevisionValue
    let restrictionDigest authorization = authorization.restrictionDigestValue
