namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

type Notice =
    | ModelUnavailable of string
    | FrameOverflowed of FrameOverflow
    | InputRefused of string

type ModelBinding =
    { identity: ModelIdentity
      provider: string
      endpoint: string
      credentialPrincipal: string
      authorityRevision: Revision }

type ModelToolRequest = { tool: ToolName; args: Args }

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

type Model =
    { binding: unit -> ModelBinding
      respond: Prompt -> CancellationToken -> Task<ModelResponse> }

type ToolBinding =
    { contract: ToolContractRef
      implementationDigest: Digest
      invoke: Args -> Task<ToolOutcome> }

type Tools =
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
      authorityRevision: Revision
      catalogRevision: Revision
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
      args: Args
      implementationDigest: Digest
      authorityRevision: Revision
      catalogRevision: Revision
      status: EffectAttemptStatus
      outcome: ToolOutcome option }

// State that a tool validates but does not mutate until its successful ToolResolved is committed. Because the target
// mutation is deferred, prospective-frame rejection proves Refused; ordinary effects must use `none`.
type DeferredEffectState =
    { previewGenesis: EffectAttempt -> ToolOutcome -> Task<Genesis option>
      commit: int64 -> EffectAttempt -> ToolOutcome -> Task<unit> }

module DeferredEffectState =
    let none: DeferredEffectState =
        { previewGenesis = fun _ _ -> Task.FromResult None
          commit = fun _ _ _ -> Task.FromResult() }

type ProviderArtifact =
    { replySeq: SemanticSeq
      basedOn: SemanticSeq
      frameDigest: Digest
      model: ModelIdentity
      provider: string
      endpoint: string
      credentialPrincipal: string
      authorityRevision: Revision
      catalogRevision: Revision
      artifactDigest: Digest
      artifact: string }

type Delivery = { sequence: SemanticSeq; text: string }

type SemanticRecord =
    { sequence: SemanticSeq
      timestamp: int64
      event: Event }

type Snapshot =
    { watermark: SemanticSeq; state: State }

type GenesisAuthority =
    { roleIdentity: string
      projectIdentity: string
      constitutionSource: string
      constitution: string
      constitutionDigest: Digest
      profileSource: string option
      profile: string option
      profileDigest: Digest option
      createdAt: Instant }

type Ingress =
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

type Ui =
    { deliver: SemanticSeq -> string -> Task<unit>
      stream: string -> unit
      notify: Notice -> Task<unit> }

type RuntimeStatus =
    { inFlight: int
      openToolCalls: int
      watermark: SemanticSeq
      idle: bool
      modelPaused: bool }

module RuntimeStatus =
    let empty =
        { inFlight = 0
          openToolCalls = 0
          watermark = SemanticSeq 0L
          idle = true
          modelPaused = false }
