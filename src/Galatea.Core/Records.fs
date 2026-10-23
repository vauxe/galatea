namespace Galatea.Core

/// Who produced an Input. Galatea serves one user; every other source is a Session,
/// a Call result, or a named Runtime action.
[<RequireQualifiedAccess>]
type InputSource =
    | User
    | Session of SessionId
    | Call of CallId
    | Runtime of string

module InputSource =
    /// Canonical text for identities, history, and model-visible attribution.
    let key =
        function
        | InputSource.User -> "user"
        | InputSource.Session id -> "session:" + SessionId.toText id
        | InputSource.Call id -> "call:" + CallId.toText id
        | InputSource.Runtime name -> "runtime:" + name

    let header source = "Source: " + key source

    /// The Input identity of a request that a source identifies by its own request ID.
    let request source (requestId: string) =
        InputId.derive [ key source; requestId ]

type SessionBinding =
    { model: string
      dialect: string
      reasoningEffort: string option
      workingDirectory: string
      tools: Set<string>
      readScope: string list
      writeScope: string list }

type BindingChange =
    { model: string option
      reasoningEffort: string option option
      workingDirectory: string option
      tools: Set<string> option
      readScope: string list option
      writeScope: string list option }

module BindingChange =
    let empty =
        { model = None
          reasoningEffort = None
          workingDirectory = None
          tools = None
          readScope = None
          writeScope = None }

    let apply (binding: SessionBinding) (change: BindingChange) =
        { binding with
            model = change.model |> Option.defaultValue binding.model
            reasoningEffort = change.reasoningEffort |> Option.defaultValue binding.reasoningEffort
            workingDirectory = change.workingDirectory |> Option.defaultValue binding.workingDirectory
            tools = change.tools |> Option.defaultValue binding.tools
            readScope = change.readScope |> Option.defaultValue binding.readScope
            writeScope = change.writeScope |> Option.defaultValue binding.writeScope }

type DelegationBrief =
    { definition: WorkDefinition
      inputs: AgentContent
      binding: SessionBinding
      goal: bool }

type DelegationRevision =
    { objective: ExactText option
      inputs: AgentContent option
      tools: Set<string> option
      workingDirectory: string option
      readScope: string list option
      writeScope: string list option
      requiredChecks: Set<string> option
      goal: bool option
      deadline: Instant option }

/// The parent's assignment and authority bounds; execution policy belongs to Work.
type DelegationGrant =
    { definition: WorkDefinition
      inputs: AgentContent
      binding: SessionBinding }

type ChildAssignment =
    { call: CallId
      parent: SessionId
      revision: int64
      grant: DelegationGrant
      review: ReviewSubject option }

type Session =
    { id: SessionId
      selector: string
      title: string option
      preview: string option
      binding: SessionBinding
      assignment: ChildAssignment option }

[<RequireQualifiedAccess>]
type InputKind =
    | Message
    | ContextOnly of metadata: string
    | ToolResult of providerCallId: string
    | PendingResult of providerCallId: string
    | DeferredResult
    | Control
    | Continuation
    | Summary of coveredThrough: int64
    | Presentation

/// A Session inbox record, including external messages and Runtime-produced context.
type Input =
    { id: InputId
      session: SessionId
      position: int64
      source: InputSource
      kind: InputKind
      content: AgentContent }

type ToolDeclaration =
    { name: string
      description: string
      inputSchema: ExactText
      contractKey: string }

module ToolDeclaration =
    let create name description inputSchema =
        { name = name
          description = description
          inputSchema = inputSchema
          contractKey =
            Canonical.encodeFields [ name; ExactText.value inputSchema ]
            |> Utf8.encode
            |> ContentDigest.compute
            |> ContentDigest.toText }

type NativeToolCall =
    { providerCallId: string
      name: string
      arguments: ExactText }

type ToolRequest = { name: string; arguments: ExactText }

module ToolRequest =
    let ofNative (call: NativeToolCall) =
        { name = call.name
          arguments = call.arguments }

[<RequireQualifiedAccess>]
type TranscriptItem =
    | Input of InputSource * AgentContent
    | AssistantText of AgentContent
    | ToolCall of NativeToolCall
    | ToolResult of providerCallId: string * content: AgentContent

type NativeEnvelope =
    { startIndex: int
      itemCount: int
      outputTokens: int64 option
      dialect: string
      model: string
      prefixDigest: string
      predecessorsRemoved: bool
      content: ExactText }

type CompactionCut =
    { position: int64
      itemCount: int
      retained: TranscriptItem list
      retainedEnvelopes: NativeEnvelope list
      sourceModel: string
      originalTokens: int64
      retainedTurns: int }

[<RequireQualifiedAccess>]
type ModelPurpose =
    | Respond
    | Compact of CompactionCut

type TurnRequest =
    { session: SessionId
      purpose: ModelPurpose
      binding: SessionBinding
      prefix: AgentContent
      prefixDigest: string
      tools: ToolDeclaration list
      conversation: TranscriptItem list
      envelopes: NativeEnvelope list
      inputs: InputId list }

[<RequireQualifiedAccess>]
type ModelItem =
    | Text of AgentContent
    | ToolCall of NativeToolCall
    | Invalid of string

[<RequireQualifiedAccess>]
type StopReason =
    | Natural
    | ToolUse
    | OutputLimit
    | ContextLimit

type ModelUsage =
    { inputTokens: int64 option
      outputTokens: int64 option
      cacheReadTokens: int64 option
      cacheWriteTokens: int64 option }

module ModelUsage =
    let unknown =
        { inputTokens = None
          outputTokens = None
          cacheReadTokens = None
          cacheWriteTokens = None }

    let merge prior reported =
        let take newer older =
            match newer with
            | Some value when value >= 0L -> Some value
            | _ -> older

        { inputTokens = take reported.inputTokens prior.inputTokens
          outputTokens = take reported.outputTokens prior.outputTokens
          cacheReadTokens = take reported.cacheReadTokens prior.cacheReadTokens
          cacheWriteTokens = take reported.cacheWriteTokens prior.cacheWriteTokens }

type TurnResponse =
    { items: ModelItem list
      envelope: NativeEnvelope option
      visibleReasoning: string option
      stopReason: StopReason
      usage: ModelUsage }

[<RequireQualifiedAccess>]
type ProblemKind =
    | General
    | TooLarge
    | Interrupted

[<Struct>]
type Problem =
    { kind: ProblemKind
      detail: AgentContent }

module Problem =
    let create detail =
        { kind = ProblemKind.General
          detail = detail }

    let interrupted detail =
        { kind = ProblemKind.Interrupted
          detail = detail }

    let tooLarge detail =
        { kind = ProblemKind.TooLarge
          detail = detail }

[<RequireQualifiedAccess>]
type CallOutcome<'output> =
    | Returned of 'output
    | Refused of Problem
    | Failed of Problem
    | RetryAt of Instant * Problem
    | Indeterminate of Problem

module CallOutcome =
    let map convert =
        function
        | CallOutcome.Returned value -> CallOutcome.Returned(convert value)
        | CallOutcome.Refused problem -> CallOutcome.Refused problem
        | CallOutcome.Failed problem -> CallOutcome.Failed problem
        | CallOutcome.RetryAt(at, problem) -> CallOutcome.RetryAt(at, problem)
        | CallOutcome.Indeterminate problem -> CallOutcome.Indeterminate problem

[<RequireQualifiedAccess>]
type ToolOutput =
    | Content of AgentContent option
    | Check of CheckReport

[<RequireQualifiedAccess>]
type ReplayPolicy =
    | Repeatable
    | AtMostOnce

[<RequireQualifiedAccess>]
type AttemptKind =
    | Execute
    | Reconcile

[<RequireQualifiedAccess>]
type CallTarget =
    | Model
    | Tool of ToolRequest * providerCallId: string option
    | Reply of AgentContent * goal: Work option

module CallTarget =
    let nativeTool (call: NativeToolCall) =
        CallTarget.Tool(ToolRequest.ofNative call, Some call.providerCallId)

/// A logical operation. Each model Attempt retains the request composed for that execution.
type Call =
    { id: CallId
      session: SessionId
      position: int64
      parent: CallId option
      target: CallTarget
      binding: SessionBinding
      adapterFingerprint: string
      replayPolicy: ReplayPolicy
      exclusionKey: string option }

[<RequireQualifiedAccess>]
type AttemptOutput =
    | Model of TurnResponse
    | Tool of ToolOutput

type Attempt =
    { id: AttemptId
      call: CallId
      number: int64
      position: int64
      kind: AttemptKind
      startedAt: Instant
      completedAt: Instant option
      request: TurnRequest option
      outcome: CallOutcome<AttemptOutput> option
      usage: ModelUsage }

[<RequireQualifiedAccess>]
type CallState =
    | Admitted
    | Running
    | Settled
    | Blocked

type TextDelta =
    { session: SessionId
      turn: CallId
      attempt: AttemptId
      reasoning: bool
      text: string }

type AttemptContext =
    { session: SessionId
      binding: SessionBinding
      callId: CallId
      attemptId: AttemptId
      kind: AttemptKind
      deadline: Instant
      stream: TextDelta -> unit
      observeUsage: ModelUsage -> unit }

type ExecutionLimits =
    { maxRunningCalls: int
      maxProviderTurns: int
      maxAttempts: int
      maxPendingInputs: int
      maxRootSessions: int
      maxSubagents: int
      maxOutputRepairs: int
      maxGoalContinuations: int
      maxOutputTokens: int64 }

module ExecutionLimits =
    let defaults =
        { maxRunningCalls = 16
          maxProviderTurns = 4
          maxAttempts = 3
          maxPendingInputs = 128
          maxRootSessions = 128
          maxSubagents = 8
          maxOutputRepairs = 3
          maxGoalContinuations = 5
          maxOutputTokens = 8192L }

[<RequireQualifiedAccess>]
type SessionControl =
    | Pause
    | Compact
    | Resume
    | Cancel
    | Close
    | Budget of int64
    | Bind of BindingChange
    | Goal of expectedRevision: int64 * definition: WorkDefinition option

type ControlState =
    { compactRequested: bool
      budgetPaused: bool
      paused: bool
      ended: bool
      cancelPosition: int64
      budget: int64 option
      outputRepairs: int }

module ControlState =
    let initial =
        { compactRequested = false
          budgetPaused = false
          paused = false
          ended = false
          cancelPosition = 0L
          budget = None
          outputRepairs = 0 }

[<RequireQualifiedAccess>]
type BlockedCallResolution =
    | Retry of Problem
    | Returned of ToolOutput
    | Failed of Problem
