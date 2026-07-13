namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type InputId = InputId of string
type AuthorityRevision = AuthorityRevision of string

type RuntimeNotice =
    | ModelUnavailable of string
    | FrameOverflowed of FrameOverflow
    | InputRefused of string
    | EffectBlocked of ToolCallId * string

type ModelBinding =
    { identity: ModelIdentity
      provider: string
      endpoint: string
      credentialPrincipal: string
      authorityRevision: AuthorityRevision }

type ModelToolRequest = { tool: ToolName; args: ToolArgs }

type ModelResponsePart =
    | ModelContent of ContentPart
    | ModelToolCall of ModelToolRequest

[<RequireQualifiedAccess>]
type ModelTermination =
    | Complete
    | OutputLimit

type ModelResponse =
    { parts: ModelResponsePart list
      artifact: string option
      termination: ModelTermination }

module ModelResponse =
    let ofParts parts artifact =
        { parts = parts
          artifact = artifact
          termination = ModelTermination.Complete }

    let withTermination termination response =
        { response with
            termination = termination }

    let textOnly text artifact =
        ofParts (if text = "" then [] else [ ModelContent(Text text) ]) artifact

type ModelClient =
    { binding: unit -> ModelBinding
      respond: Prompt -> CancellationToken -> Task<ModelResponse> }

type Quiescence =
    | ProvenStopped
    | MayStillRun

type ToolInvocation =
    { callId: ToolCallId
      contract: ToolContractRef
      args: ToolArgs }

type EffectAttempt =
    { callId: ToolCallId
      contract: ToolContractRef
      args: ToolArgs
      implementationDigest: Digest
      authorityRevision: AuthorityRevision
      catalogRevision: CatalogRevision
      bindingSetDigest: Digest
      outcome: ToolOutcome option
      quiescence: Quiescence }

type EffectObservation =
    { outcome: ToolOutcome
      quiescence: Quiescence }

type PreparedEffectInvocation = EffectAttempt -> Task<EffectObservation>

type EffectReconciliation =
    | OutcomeRecovered of EffectObservation
    | InvocationStopped
    | StillUnknown of string

type ImmediateToolBinding =
    { contract: ToolContractRef
      implementationDigest: Digest
      invoke: ToolArgs -> Task<ToolOutcome> }

type EffectfulToolBinding =
    { contract: ToolContractRef
      implementationDigest: Digest
      preflight: ToolArgs -> Result<PreparedEffectInvocation, ToolRefusal>
      reconcile: EffectAttempt -> Task<EffectReconciliation> }

type ToolBinding =
    | Immediate of ImmediateToolBinding
    | Effectful of EffectfulToolBinding

module ToolBinding =
    let contract =
        function
        | Immediate binding -> binding.contract
        | Effectful binding -> binding.contract

    let implementationDigest =
        function
        | Immediate binding -> binding.implementationDigest
        | Effectful binding -> binding.implementationDigest

type ToolActivation =
    { catalogRevision: CatalogRevision
      authorityRevision: AuthorityRevision
      bindingSetDigest: Digest }

type ToolRuntime =
    { catalog: ToolCatalogView
      activation: ToolActivation
      bindings: Map<ToolContractRef, ToolBinding> }

module ToolRuntime =
    let resolve contract runtime =
        match Map.tryFind contract runtime.bindings with
        | Some binding when ToolBinding.contract binding = contract -> Some binding
        | _ -> None

type ModelAttemptStatus =
    | ModelOpen
    | ModelAccepted
    | ModelFailed
    | ModelInterrupted

and ModelAttempt =
    { id: string
      basedOn: SemanticSeq
      frameDigest: Digest
      model: ModelIdentity
      provider: string
      endpoint: string
      credentialPrincipal: string
      authorityRevision: AuthorityRevision
      catalogRevision: CatalogRevision
      toolAuthorityRevision: AuthorityRevision
      bindingSetDigest: Digest
      budgetChars: int
      status: ModelAttemptStatus
      error: string option
      replySeq: SemanticSeq option }

// Projection work derived from a tool outcome. It may preview the next standing frame before ToolResolved commits, then
// update rebuildable projections after that semantic commit. Ordinary effects use `none`.
type ToolOutcomeProjection =
    { previewStanding: ToolInvocation -> ToolOutcome -> Task<StandingMaterial option>
      apply: int64 -> ToolInvocation -> ToolOutcome -> Task<unit> }

module ToolOutcomeProjection =
    let none: ToolOutcomeProjection =
        { previewStanding = fun _ _ -> Task.FromResult None
          apply = fun _ _ _ -> Task.FromResult() }

type ProviderArtifact =
    { replySeq: SemanticSeq
      basedOn: SemanticSeq
      frameDigest: Digest
      model: ModelIdentity
      provider: string
      endpoint: string
      credentialPrincipal: string
      authorityRevision: AuthorityRevision
      catalogRevision: CatalogRevision
      artifactDigest: Digest
      artifact: string }

type PendingDelivery = { sequence: SemanticSeq; text: string }

type SemanticRecord =
    { sequence: SemanticSeq
      timestamp: int64
      event: Event }

type SemanticSnapshot =
    { watermark: SemanticSeq; state: State }

type GenesisRecord =
    { roleIdentity: string
      projectIdentity: string
      constitutionSource: string
      constitution: string
      constitutionDigest: Digest
      profileSource: string option
      profile: string option
      profileDigest: Digest option
      createdAt: Instant }

type AuthenticatedInput =
    { inputId: InputId
      principal: Principal
      content: ContentPart list }

// A scheduled wake becomes ordinary authenticated input when it is due. The absolute instant is repeated in the
// semantic content because Event.Input intentionally does not retain the operational input id; this makes consumed
// wakes derivable from semantic history without consulting a second authority.
module WakeInput =

    [<Literal>]
    let private prefix = "(scheduled wake "

    [<Literal>]
    let private suffix = " is due)"

    let create (Instant milliseconds) : AuthenticatedInput =
        let instant = milliseconds.ToString(Globalization.CultureInfo.InvariantCulture)

        { inputId = InputId("wake:" + instant)
          principal = Principal "clock"
          content = [ Text(prefix + instant + suffix) ] }

    let tryInstant =
        function
        | Input(Principal "clock", [ Text text ]) when
            text.StartsWith(prefix, StringComparison.Ordinal)
            && text.EndsWith(suffix, StringComparison.Ordinal)
            ->
            let raw = text.Substring(prefix.Length, text.Length - prefix.Length - suffix.Length)

            match
                Int64.TryParse(
                    raw,
                    Globalization.NumberStyles.AllowLeadingSign,
                    Globalization.CultureInfo.InvariantCulture
                )
            with
            | true, milliseconds -> Some(Instant milliseconds)
            | _ -> None
        | _ -> None

type InputCommit =
    | InputCommitted of SemanticSeq
    | InputDuplicate of SemanticSeq
    | InputConflict

type ExistingInput =
    | ExistingDuplicate of SemanticSeq
    | ExistingConflict

type EffectAttemptOpenResult =
    | EffectAttemptOpened
    | EffectAttemptExists of EffectAttempt
    | EffectBindingChanged of expected: Digest * actual: Digest

type Clock = { now: unit -> Instant }

type OutputSink =
    { deliver: SemanticSeq -> string -> Task<unit>
      stream: string -> unit
      notify: RuntimeNotice -> Task<unit> }

type RuntimeStatus =
    { inFlightCommands: int
      openToolCalls: int
      watermark: SemanticSeq
      idle: bool
      modelPaused: bool
      blockedOnEffect: ToolCallId option }

module RuntimeStatus =
    let empty =
        { inFlightCommands = 0
          openToolCalls = 0
          watermark = SemanticSeq 0L
          idle = true
          modelPaused = false
          blockedOnEffect = None }
