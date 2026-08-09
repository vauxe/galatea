namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<Struct>]
type SubagentId = private SubagentId of string

module SubagentId =

    let derive agent action =
        let digest =
            Canonical.fields [ "galatea-subagent-v1"; AgentId.toText agent; ActionId.toText action ]
            |> Utf8.encode
            |> Codec.digest

        SubagentId("subagent_" + digest)

    let tryParse (value: string) =
        if
            isNull value
            || value.Length <> 73
            || not (value.StartsWith("subagent_", StringComparison.Ordinal))
        then
            Error IdentityError.InvalidFormat
        else
            match ContentDigest.tryParse (value.Substring 9) with
            | Error _ -> Error IdentityError.InvalidFormat
            | Ok _ -> Ok(SubagentId value)

    let toText (SubagentId value) = value

[<RequireQualifiedAccess>]
type SubagentLimit =
    | Active
    | Tools
    | Turns
    | ActionsPerTurn
    | Depth
    | Duration
    | History

[<RequireQualifiedAccess>]
type SubagentLimitsError = Invalid of SubagentLimit

type SubagentLimits =
    private
        { admissionValue: AdmissionLimits
          threadValue: ThreadLimits
          maximumActiveValue: int
          maximumToolsValue: int
          maximumTurnsValue: int
          maximumActionsPerTurnValue: int
          maximumDepthValue: int
          maximumDurationMillisecondsValue: int64
          maximumHistoryItemsValue: int }

module SubagentLimits =

    let tryCreate
        admission
        threads
        maximumActive
        maximumTools
        maximumTurns
        maximumActionsPerTurn
        maximumDepth
        maximumDurationMilliseconds
        maximumHistoryItems
        =
        if maximumActive < 0 then
            Error(SubagentLimitsError.Invalid SubagentLimit.Active)
        elif maximumTools < 0 then
            Error(SubagentLimitsError.Invalid SubagentLimit.Tools)
        elif maximumTurns <= 0 then
            Error(SubagentLimitsError.Invalid SubagentLimit.Turns)
        elif maximumActionsPerTurn < 0 then
            Error(SubagentLimitsError.Invalid SubagentLimit.ActionsPerTurn)
        elif maximumDepth <= 0 then
            Error(SubagentLimitsError.Invalid SubagentLimit.Depth)
        elif maximumDurationMilliseconds <= 0L then
            Error(SubagentLimitsError.Invalid SubagentLimit.Duration)
        elif maximumHistoryItems <= 0 || maximumHistoryItems >= Int32.MaxValue then
            Error(SubagentLimitsError.Invalid SubagentLimit.History)
        else
            Ok
                { admissionValue = admission
                  threadValue = threads
                  maximumActiveValue = maximumActive
                  maximumToolsValue = maximumTools
                  maximumTurnsValue = maximumTurns
                  maximumActionsPerTurnValue = maximumActionsPerTurn
                  maximumDepthValue = maximumDepth
                  maximumDurationMillisecondsValue = maximumDurationMilliseconds
                  maximumHistoryItemsValue = maximumHistoryItems }

    let admission limits = limits.admissionValue
    let threads limits = limits.threadValue

    let content limits =
        AdmissionLimits.content limits.admissionValue

    let maximumActive limits = limits.maximumActiveValue
    let maximumTools limits = limits.maximumToolsValue
    let maximumTurns limits = limits.maximumTurnsValue
    let maximumActionsPerTurn limits = limits.maximumActionsPerTurnValue
    let maximumDepth limits = limits.maximumDepthValue
    let maximumDurationMilliseconds limits = limits.maximumDurationMillisecondsValue
    let maximumHistoryItems limits = limits.maximumHistoryItemsValue

type SubagentStart =
    { initial: StateContent
      tools: ToolContractKey list
      model: ModelBinding
      environment: NonBlankText
      workingDirectory: NonBlankText
      maximumTurns: int
      maximumActionsPerTurn: int
      maximumDurationMilliseconds: int64
      createdAt: Instant }

[<RequireQualifiedAccess>]
type SubagentStatus =
    | Running
    | CancelRequested
    | Completed
    | Failed
    | Lost
    | Cancelled

[<RequireQualifiedAccess>]
type SubagentTerminalKind =
    | Completed
    | Failed
    | Lost
    | Cancelled

type Subagent =
    private
        { idValue: SubagentId
          startActionValue: ActionId
          callerThreadValue: ThreadId
          childThreadValue: ThreadContext
          initialEventValue: EventId
          initialValue: StateContent
          toolsValue: ToolContractKey list
          modelValue: ModelBinding
          environmentValue: NonBlankText
          depthValue: int
          maximumTurnsValue: int
          maximumActionsPerTurnValue: int
          maximumDurationMillisecondsValue: int64
          turnCountValue: int
          statusValue: SubagentStatus
          createdAtValue: Instant
          cancelRequestedAtValue: Instant option
          terminalValue: (SubagentTerminalKind * StateContent * Instant) option }

module Subagent =
    let id value = value.idValue
    let startAction value = value.startActionValue
    let callerThread value = value.callerThreadValue
    let childThread value = value.childThreadValue
    let initialEvent value = value.initialEventValue
    let initial value = value.initialValue
    let tools value = value.toolsValue
    let model value = value.modelValue
    let environment value = value.environmentValue
    let depth value = value.depthValue
    let maximumTurns value = value.maximumTurnsValue
    let maximumActionsPerTurn value = value.maximumActionsPerTurnValue
    let maximumDurationMilliseconds value = value.maximumDurationMillisecondsValue
    let turnCount value = value.turnCountValue
    let status value = value.statusValue
    let createdAt value = value.createdAtValue
    let cancelRequestedAt value = value.cancelRequestedAtValue
    let terminal value = value.terminalValue

[<RequireQualifiedAccess>]
type SubagentWriteDisposition =
    | Created
    | Existing

type SubagentStartResult =
    private
        { subagentValue: Subagent
          dispositionValue: SubagentWriteDisposition }

module SubagentStartResult =
    let internal create subagent disposition =
        { subagentValue = subagent
          dispositionValue = disposition }

    let subagent result = result.subagentValue
    let disposition result = result.dispositionValue

[<RequireQualifiedAccess>]
type SubagentCommandKind =
    | Steer
    | Cancel

[<RequireQualifiedAccess>]
type SubagentCommandOutcome =
    | Accepted
    | Inactive

type SubagentCommand =
    private
        { actionValue: ActionId
          subagentValue: SubagentId
          kindValue: SubagentCommandKind
          outcomeValue: SubagentCommandOutcome
          contentValue: StateContent option
          eventValue: EventId option
          recordedAtValue: Instant }

module SubagentCommand =
    let internal create action subagent kind outcome content event recordedAt =
        { actionValue = action
          subagentValue = subagent
          kindValue = kind
          outcomeValue = outcome
          contentValue = content
          eventValue = event
          recordedAtValue = recordedAt }

    let action value = value.actionValue
    let subagent value = value.subagentValue
    let kind value = value.kindValue
    let outcome value = value.outcomeValue
    let content value = value.contentValue
    let event value = value.eventValue
    let recordedAt value = value.recordedAtValue

type SubagentCommandResult =
    private
        { commandValue: SubagentCommand
          dispositionValue: SubagentWriteDisposition }

module SubagentCommandResult =
    let internal create command disposition =
        { commandValue = command
          dispositionValue = disposition }

    let command result = result.commandValue
    let disposition result = result.dispositionValue

type SubagentTerminalResult =
    private
        { subagentValue: Subagent
          dispositionValue: SubagentWriteDisposition }

module SubagentTerminalResult =
    let internal create subagent disposition =
        { subagentValue = subagent
          dispositionValue = disposition }

    let subagent result = result.subagentValue
    let disposition result = result.dispositionValue

[<RequireQualifiedAccess>]
type SubagentFailure =
    | InvalidSpecification
    | AttemptMismatch
    | ActionNotAuthorized
    | CommandConflict
    | Missing
    | ActiveLimitExhausted
    | ToolLimitExceeded
    | ToolNotGranted
    | TurnLimitExceeded
    | DepthLimitExceeded
    | DurationLimitExceeded
    | HistoryLimitExceeded
    | InvalidContent of ContentValidationError
    | InvalidContentReference of ContentFailure
    | InvalidTerminal
    | StorageCapacityExhausted
    | Thread of ThreadFailure
    | Admission of AdmissionFailure
    | Dispatcher of DispatcherFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type SubagentError =
    { actionId: ActionId option
      subagentId: SubagentId option
      reason: SubagentFailure }
