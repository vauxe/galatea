namespace Galatea.Core

[<RequireQualifiedAccess>]
type ThreadContextError =
    | NegativeTurn
    | TurnExhausted

type ThreadContext =
    private
        { idValue: ThreadId
          turnValue: int64
          workingDirectoryValue: NonBlankText }

module ThreadContext =
    let tryCreate id turn workingDirectory =
        if turn < 0L then
            Error ThreadContextError.NegativeTurn
        else
            Ok
                { idValue = id
                  turnValue = turn
                  workingDirectoryValue = workingDirectory }

    let id thread = thread.idValue
    let turn thread = thread.turnValue
    let workingDirectory thread = thread.workingDirectoryValue

    let advance thread =
        if thread.turnValue = System.Int64.MaxValue then
            Error ThreadContextError.TurnExhausted
        else
            Ok
                { thread with
                    turnValue = thread.turnValue + 1L }

    let withWorkingDirectory workingDirectory thread =
        { thread with
            workingDirectoryValue = workingDirectory }

[<RequireQualifiedAccess>]
type HistoryPositionError = | Negative

[<Struct>]
type HistoryPosition = private HistoryPosition of int64

module HistoryPosition =
    let tryCreate value =
        if value < 0L then
            Error HistoryPositionError.Negative
        else
            Ok(HistoryPosition value)

    let toInt64 (HistoryPosition value) = value

[<RequireQualifiedAccess>]
type HistorySource =
    | Event of EventSource
    | Agent of AgentId
    | Operation of OperationId

[<RequireQualifiedAccess>]
type HistoryCandidateKind =
    | Event of EventKind
    | Reply
    | StateChange
    | Operation
    | Result
    | Failure

[<RequireQualifiedAccess>]
type HistoryDetail =
    | Empty
    | Available of AgentContent
    | Unavailable

type HistoryCandidate =
    private
        { idValue: HistoryId
          positionValue: HistoryPosition
          recordedAtValue: Instant
          sourceValue: HistorySource
          kindValue: HistoryCandidateKind
          detailValue: HistoryDetail }

module HistoryCandidate =
    let create id position recordedAt source kind detail =
        { idValue = id
          positionValue = position
          recordedAtValue = recordedAt
          sourceValue = source
          kindValue = kind
          detailValue = detail }

    let id history = history.idValue
    let position history = history.positionValue
    let recordedAt history = history.recordedAtValue
    let source history = history.sourceValue
    let kind history = history.kindValue
    let detail history = history.detailValue

type ContextOmissions =
    { goals: int64
      history: int64
      memories: int64 }

type ModelContext =
    internal
        { instructionValue: AgentContent
          decisionFormatValue: AgentContent
          threadValue: ThreadContext
          profileValue: Profile
          goalsValue: Goal list
          historyValue: HistoryCandidate list
          memoriesValue: Memory list
          omissionsValue: ContextOmissions
          eventValue: AgentEvent
          permissionsValue: DecisionPermissions }

module ModelContext =
    let instruction context = context.instructionValue
    let decisionFormat context = context.decisionFormatValue
    let thread context = context.threadValue
    let profile context = context.profileValue
    let goals context = context.goalsValue
    let history context = context.historyValue
    let memories context = context.memoriesValue
    let omissions context = context.omissionsValue
    let event context = context.eventValue
    let permissions context = context.permissionsValue

[<RequireQualifiedAccess>]
type ContextBuildError =
    | InvalidLimit
    | EventThreadMismatch
    | RequiredContentTooLarge
