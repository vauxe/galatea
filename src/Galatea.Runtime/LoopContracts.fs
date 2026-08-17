namespace Galatea.Runtime

open System.Threading
open System.Threading.Tasks
open Galatea.Core

[<RequireQualifiedAccess>]
type LoopLimit =
    | ResponseBytes
    | DiagnosticBytes

[<RequireQualifiedAccess>]
type LoopLimitsError = Invalid of LoopLimit

type LoopLimits =
    private
        { stateLimitsValue: StateLimits
          callCapacityValue: ModelCallCapacity
          maximumResponseBytesValue: int64
          maximumDiagnosticBytesValue: int64 }

module LoopLimits =

    let tryCreate stateLimits callCapacity maximumResponseBytes maximumDiagnosticBytes =
        if maximumResponseBytes < 0L then
            Error(LoopLimitsError.Invalid LoopLimit.ResponseBytes)
        elif maximumDiagnosticBytes <= 0L then
            Error(LoopLimitsError.Invalid LoopLimit.DiagnosticBytes)
        else
            Ok
                { stateLimitsValue = stateLimits
                  callCapacityValue = callCapacity
                  maximumResponseBytesValue = maximumResponseBytes
                  maximumDiagnosticBytesValue = maximumDiagnosticBytes }

    let state limits = limits.stateLimitsValue
    let internal callCapacity limits = limits.callCapacityValue
    let internal maximumResponseBytes limits = limits.maximumResponseBytesValue
    let internal maximumDiagnosticBytes limits = limits.maximumDiagnosticBytesValue

type ModelRequest =
    private
        { callIdValue: ModelCallId
          contextValue: ModelContext
          authorizationValue: DispatchAuthorization }

module ModelRequest =

    let internal create call attempt =
        { callIdValue = ModelCall.id call
          contextValue = ModelCall.context call
          authorizationValue = ModelAttempt.authorization attempt }

    let id request = request.callIdValue
    let context request = request.contextValue
    let authorization request = request.authorizationValue

[<RequireQualifiedAccess>]
type ModelOutcome =
    | Returned of response: byte[] * usage: ResourceUsage option
    | Failed of diagnostic: ExactText * usage: ResourceUsage option
    | Lost of diagnostic: ExactText * usage: ResourceUsage option

type ModelAdapter =
    private
        { bindingValue: ModelBinding
          invokeValue: ModelRequest -> CancellationToken -> Task<ModelOutcome> }

module ModelAdapter =

    let create binding invoke =
        { bindingValue = binding
          invokeValue = invoke }

    let binding adapter = adapter.bindingValue

    let internal invoke request cancellation adapter =
        adapter.invokeValue request cancellation

type ProposalDecoder = ModelCallId -> byte[] -> Result<Proposal, ExactText>
