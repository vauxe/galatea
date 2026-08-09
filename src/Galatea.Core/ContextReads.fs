namespace Galatea.Core

[<RequireQualifiedAccess>]
type RequiredContextKind =
    | OpenOperation
    | Capability
    | Limit

[<RequireQualifiedAccess>]
type RequiredContextRef =
    | OpenOperation of ActionId
    | Capability of ProposalItemName
    | Limit of ProposalItemName

module RequiredContextRef =
    let kind =
        function
        | RequiredContextRef.OpenOperation _ -> RequiredContextKind.OpenOperation
        | RequiredContextRef.Capability _ -> RequiredContextKind.Capability
        | RequiredContextRef.Limit _ -> RequiredContextKind.Limit

type RequiredContextItem =
    private
        { referenceValue: RequiredContextRef
          revisionValue: Revision
          contentValue: StateContent }

module RequiredContextItem =
    let create reference revision content =
        { referenceValue = reference
          revisionValue = revision
          contentValue = content }

    let reference item = item.referenceValue
    let revision item = item.revisionValue

    let kind item =
        item.referenceValue |> RequiredContextRef.kind

    let content item = item.contentValue

type ContextCapabilities =
    private
        { revisionValue: Revision
          valuesValue: ActionCapabilities }

module ContextCapabilities =
    let create revision values =
        { revisionValue = revision
          valuesValue = values }

    let revision capabilities = capabilities.revisionValue
    let values capabilities = capabilities.valuesValue

[<RequireQualifiedAccess>]
type ContextCurrentRef =
    | State of CurrentStateRef
    | Thread of ThreadId
    | Capabilities of ThreadId
    | Required of RequiredContextRef

type ContextRead =
    private
        { targetValue: ContextCurrentRef
          revisionValue: Revision }

module ContextRead =
    let create target revision =
        { targetValue = target
          revisionValue = revision }

    let target read = read.targetValue
    let revision read = read.revisionValue

[<RequireQualifiedAccess>]
type ContextReadSetError =
    | InvalidLimit
    | LimitExceeded
    | Duplicate of ContextCurrentRef

type ContextReadSet = private ContextReadSet of Map<ContextCurrentRef, Revision>

module ContextReadSet =
    let tryCreate maximumReads reads =
        if maximumReads < 0 then
            Error ContextReadSetError.InvalidLimit
        else
            BoundedMap.collect
                maximumReads
                ContextRead.target
                ContextRead.revision
                ContextReadSetError.LimitExceeded
                ContextReadSetError.Duplicate
                reads
            |> Result.map ContextReadSet

    let tryFind target (ContextReadSet values) = Map.tryFind target values
    let values (ContextReadSet values) = Map.toList values
