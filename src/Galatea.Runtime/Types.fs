namespace Galatea.Runtime

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type InputId = InputId of string

module InputId =

    [<Literal>]
    let maxUtf8Bytes = 256

    let isValid (InputId value) =
        not (String.IsNullOrEmpty value)
        && try
            Utf8.byteCount value <= maxUtf8Bytes
           with :? EncoderFallbackException ->
               false

type AuthorityRevision = AuthorityRevision of string

type RuntimeNotice =
    | ModelUnavailable of string
    | FrameOverflowed of FrameOverflow
    | InputRefused of string
    | EffectBlocked of ToolCallId * string
    | CadenceLimitReached of int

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

// Provider adapters normalize their wire usage to totalInputTokens. Cache fields are a breakdown of that total, not
// values that a consumer should add again.
type ModelUsage =
    { totalInputTokens: int64
      outputTokens: int64
      cacheReadTokens: int64
      cacheWriteTokens: int64 }

[<RequireQualifiedAccess>]
type ModelTermination =
    | Complete
    | OutputLimit

type ModelResponse =
    { parts: ModelResponsePart list
      artifact: string option
      termination: ModelTermination
      usage: ModelUsage option }

module ModelResponse =
    let ofParts parts artifact =
        { parts = parts
          artifact = artifact
          termination = ModelTermination.Complete
          usage = None }

    let withTermination termination response =
        { response with
            termination = termination }

    let withUsage usage response = { response with usage = Some usage }

    let textOnly text artifact =
        ofParts (if text = "" then [] else [ ModelContent(Text text) ]) artifact

type ModelClient =
    { binding: ModelBinding
      respond: ModelFrame -> CancellationToken -> Task<ModelResponse> }

[<RequireQualifiedAccess>]
type EffectAttemptProgress =
    | Open
    | Barrier of outcomeSequence: SemanticSeq * outcome: ToolOutcome
    | Closed of outcomeSequence: SemanticSeq * outcome: ToolOutcome

type ToolActivation =
    { catalogRevision: CatalogRevision
      authorityRevision: AuthorityRevision
      bindingSetDigest: Digest }

type EffectAttempt =
    { call: ToolCall
      implementationDigest: Digest
      activation: ToolActivation
      progress: EffectAttemptProgress }

[<RequireQualifiedAccess>]
type OperationalBlock =
    | Ready
    | ModelPaused
    | EffectBlocked of ToolCallId
    | CadenceLimited of int

[<RequireQualifiedAccess>]
type DispatchedEffectOutcome =
    | Returned of ToolReturn
    | Uncertain of EffectUncertainty

type EffectObservation =
    | ProvenStopped of ToolOutcome
    | MayStillRun of DispatchedEffectOutcome

module EffectObservation =
    let outcome =
        function
        | ProvenStopped outcome -> outcome
        | MayStillRun(DispatchedEffectOutcome.Returned returned) -> Returned returned
        | MayStillRun(DispatchedEffectOutcome.Uncertain uncertainty) -> Uncertain uncertainty

    let retainsBarrier =
        function
        | ProvenStopped _ -> false
        | MayStillRun _ -> true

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

type ToolRuntime =
    { catalog: ToolCatalogView
      activation: ToolActivation
      bindings: Map<ToolContractRef, ToolBinding> }

module ToolRuntime =
    let resolve contract runtime =
        match Map.tryFind contract runtime.bindings with
        | Some binding when ToolBinding.contract binding = contract -> Some binding
        | _ -> None

[<RequireQualifiedAccess>]
type ModelAttemptProgress =
    | Open
    | Accepted of replySequence: SemanticSeq
    | Failed of error: string
    | Interrupted of error: string

type ModelAttempt =
    { id: string
      basedOn: SemanticSeq
      frameDigest: Digest
      binding: ModelBinding
      toolActivation: ToolActivation
      admissionCapacityUnits: int
      progress: ModelAttemptProgress }

// Projection work derived from a tool outcome. It may preview the next standing frame before ToolResolved commits, then
// update rebuildable projections after that semantic commit. Ordinary effects use `none`.
type ToolOutcomeProjection =
    { previewStanding: ToolCall -> ToolOutcome -> Task<StandingMaterial option>
      apply: int64 -> ToolCall -> ToolOutcome -> Task<unit> }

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

type GenesisRecord =
    { roleIdentity: string
      projectIdentity: string
      constitutionSource: string
      constitution: string
      profileSource: string option
      profile: string option
      createdAt: Instant }

module GenesisRecord =

    let core record : Genesis =
        { constitution = [ Text record.constitution ] }

type AttributedInput =
    { inputId: InputId
      principal: Principal
      content: ContentPart list }

// A scheduled wake becomes ordinary adapter-attributed input when it is due. The absolute instant is repeated in the
// semantic content because Event.Input intentionally does not retain the operational input id. The append boundary
// reserves `clock` for this canonical id/content pair, so consumption remains derivable from semantic history.
module WakeInput =

    [<Literal>]
    let private prefix = "(scheduled wake "

    [<Literal>]
    let private suffix = " is due)"

    let create (Instant milliseconds) : AttributedInput =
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

module AttributedInput =

    let validate input =
        if not (InputId.isValid input.inputId) then
            Error(sprintf "inputId must be 1..%d UTF-8 bytes" InputId.maxUtf8Bytes)
        elif not (Principal.isValid input.principal) then
            Error(sprintf "principal must be 1..%d UTF-8 bytes" Principal.maxUtf8Bytes)
        elif input.principal = Principal "clock" then
            match WakeInput.tryInstant (Input(input.principal, input.content)) with
            | Some instant when input = WakeInput.create instant -> Ok()
            | _ -> Error "the clock principal is reserved for canonical scheduled-wake input"
        else
            Ok()

    let admittedEvent input admittedContent =
        match validate input with
        | Error reason -> Error reason
        | Ok() when input.principal = Principal "clock" && admittedContent <> input.content ->
            Error "a scheduled-wake input cannot change during admission"
        | Ok() -> Ok(Input(input.principal, admittedContent))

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
      notify: RuntimeNotice -> Task<unit> }

[<RequireQualifiedAccess>]
type RuntimeCadence =
    | AtRest
    | ModelActive
    | ToolsActive of pending: int
    | ModelPaused
    | EffectBlocked of ToolCallId
    | CadenceLimited of int

type RuntimeStatus =
    { cadence: RuntimeCadence
      watermark: SemanticSeq }

module RuntimeStatus =
    let empty =
        { cadence = RuntimeCadence.AtRest
          watermark = SemanticSeq 0L }
