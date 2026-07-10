namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type RuntimeNotice =
    | ModelUnavailable of string
    | FrameOverflowed of FrameOverflow
    | InputRefused of string

type ModelBinding =
    { identity: ModelIdentity
      provider: string
      endpoint: string
      credentialPrincipal: string
      authorityRevision: AuthorityRevision }

type ModelToolRequest = { tool: ToolName; args: ToolArgs }

type ModelResponsePart =
    | ModelText of string
    | ModelToolCall of ModelToolRequest

type ModelResponse =
    { parts: ModelResponsePart list
      artifact: string option }

module ModelResponse =
    let ofParts parts artifact = { parts = parts; artifact = artifact }

    let textOnly text artifact =
        ofParts (if text = "" then [] else [ ModelText text ]) artifact

type ModelClient =
    { binding: unit -> ModelBinding
      respond: Prompt -> CancellationToken -> Task<ModelResponse> }

type ToolBinding =
    { contract: ToolContractRef
      implementationDigest: Digest
      invoke: ToolArgs -> Task<ToolOutcome> }

type ToolRuntime =
    { catalog: unit -> ToolCatalogView
      resolve: ToolContractRef -> ToolBinding option
      reconcile: EffectAttempt -> Task<ToolOutcome option> }

and ModelAttemptStatus =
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
      budgetChars: int
      status: ModelAttemptStatus
      error: string option
      replySeq: SemanticSeq option }

and EffectAttemptStatus =
    | EffectOpen
    | EffectTerminal

and EffectAttempt =
    { callId: ToolCallId
      contract: ToolContractRef
      args: ToolArgs
      implementationDigest: Digest
      authorityRevision: AuthorityRevision
      catalogRevision: CatalogRevision
      status: EffectAttemptStatus
      outcome: ToolOutcome option }

// Projection work derived from a tool outcome. It may preview the next standing frame before ToolResolved commits, then
// update rebuildable projections after that semantic commit. Ordinary effects use `none`.
type ToolOutcomeProjection =
    { previewGenesis: EffectAttempt -> ToolOutcome -> Task<Genesis option>
      apply: int64 -> EffectAttempt -> ToolOutcome -> Task<unit> }

module ToolOutcomeProjection =
    let none: ToolOutcomeProjection =
        { previewGenesis = fun _ _ -> Task.FromResult None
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
      modelPaused: bool }

module RuntimeStatus =
    let empty =
        { inFlightCommands = 0
          openToolCalls = 0
          watermark = SemanticSeq 0L
          idle = true
          modelPaused = false }
